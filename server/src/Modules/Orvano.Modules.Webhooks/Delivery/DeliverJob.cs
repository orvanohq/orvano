using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Outbound;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Webhooks.Endpoints;
using Orvano.Modules.Webhooks.Persistence;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>
/// <c>webhooks.deliver</c>, one endpoint's delivery lane (spec 0058, "Lane"): it takes the endpoint's lease, then
/// picks the oldest due message under the endpoint's row lock, sends it with no transaction open, and records the try,
/// its log row, the next state from the retry table and the endpoint's health, until nothing is due or its budget is
/// spent. A job that finds a live lease ends at once: the holder sees the work at its next pick. A holder that lost its
/// lease during a slow send records that try and stops.
/// </summary>
internal sealed partial class DeliverJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    ISecretProtector secrets,
    WebhookSender sender,
    IJobQueue queue,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    IWebhookJitter jitter,
    IOptions<WebhooksOptions> options,
    WebhooksMetrics metrics,
    TimeProvider time,
    ILogger<DeliverJob> logger) : IJobHandler<DeliverPayload>
{
    private TimeSpan LeaseLength => options.Value.Timeout + WebhookJobs.LeaseMargin;

    public async Task HandleAsync(JobContext<DeliverPayload> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var (webhookId, projectId) = (job.Payload.WebhookId, job.Payload.ProjectId);
        var token = Guid.NewGuid();
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            var now = time.GetUtcNow();
            var take = await LaneStore.TakeAsync(connection, transaction, projectId, webhookId, now, now + LeaseLength, token, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (take != LeaseTake.Taken)
            {
                return;
            }
        }

        var organizationId = job.OrganizationId ?? (await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false))?.OrganizationId;
        try
        {
            await DrainAsync(webhookId, projectId, organizationId, token, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await TryReleaseAsync(webhookId, projectId, token).ConfigureAwait(false);
            throw;
        }
    }

    private async Task DrainAsync(WebhookId webhookId, ProjectId projectId, OrganizationId? organizationId, Guid token, CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        var sends = 0;
        while (true)
        {
            OpenMessage message;
            StoredWebhook webhook;
            await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
                if (!await LaneStore.LockAsync(connection, transaction, projectId, webhookId, token, cancellationToken).ConfigureAwait(false)
                    || await WebhookStore.FindAsync(connection, transaction, projectId, webhookId, forUpdate: false, cancellationToken).ConfigureAwait(false) is not { } found)
                {
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }

                webhook = found.Webhook;
                var now = time.GetUtcNow();
                if (!webhook.Enabled)
                {
                    Canceled(await MessageStore.CancelOpenAsync(connection, transaction, projectId, webhookId, now, cancellationToken).ConfigureAwait(false));
                }

                // The check under the row lock before the lease goes back: work queued while this lane ran is seen here.
                var picked = await MessageStore.PickAsync(connection, transaction, projectId, webhookId, now, testsOnly: !webhook.Enabled, cancellationToken).ConfigureAwait(false);
                if (picked is null)
                {
                    await LaneStore.ReleaseAsync(connection, transaction, projectId, webhookId, token, cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (sends >= WebhookJobs.LaneMaxSends || time.GetElapsedTime(started) >= WebhookJobs.LaneBudget)
                {
                    await LaneStore.ReleaseAsync(connection, transaction, projectId, webhookId, token, cancellationToken).ConfigureAwait(false);
                    await WebhookJobs.WakeAsync(queue, connection, transaction, webhookId, projectId, organizationId, cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }

                var until = now + LeaseLength;
                await LaneStore.ExtendAsync(connection, transaction, projectId, webhookId, until, token, cancellationToken).ConfigureAwait(false);
                await MessageStore.MarkSendingAsync(connection, transaction, projectId, picked.Id, until, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                message = picked;
            }

            sends++;
            var startedAt = time.GetUtcNow();
            var result = await SendAsync(message, webhook, startedAt, cancellationToken).ConfigureAwait(false);
            bool stillHeld;
            await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
                stillHeld = await LaneStore.LockAsync(connection, transaction, projectId, webhookId, token, cancellationToken).ConfigureAwait(false);
                var current = await WebhookStore.FindAsync(connection, transaction, projectId, webhookId, forUpdate: false, cancellationToken).ConfigureAwait(false);
                await RecordAsync(connection, transaction, current?.Webhook ?? webhook, webhook.Url, current is not null, message, result, startedAt, organizationId, cancellationToken).ConfigureAwait(false);
                await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            }

            if (!stillHeld)
            {
                LogLeaseLost(logger, webhookId);
                return;
            }
        }
    }

    private async Task<SendResult> SendAsync(OpenMessage message, StoredWebhook webhook, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var keys = new List<byte[]>(2);
        var secretTexts = new List<string>(4);
        try
        {
            var scope = SecretScope.ForProject(webhook.ProjectId);
            var context = webhook.Id.ToString();
            Open(await secrets.UnprotectAsync(scope, WebhookSecret.Purpose, webhook.Secret, context, cancellationToken).ConfigureAwait(false));
            if (webhook.LivePreviousUntil(now) is not null && webhook.PreviousSecret is { } previous)
            {
                Open(await secrets.UnprotectAsync(scope, WebhookSecret.Purpose, previous, context, cancellationToken).ConfigureAwait(false));
            }
        }
        catch (SecretProtectionException)
        {
            return new SendResult(DeliveryOutcome.Fail(DeliveryOutcome.SecretUnavailable), new ExchangeLog([], null, null, false, false));
        }

        var body = Encoding.UTF8.GetBytes(message.Body);
        var timestamp = now.ToUnixTimeSeconds();
        var id = message.Id.ToString();
        var request = new WebhookRequest(new Uri(webhook.Url), id, timestamp, WebhookSigner.Sign(id, timestamp, body, keys), body, secretTexts);
        var result = await sender.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (result.Outcome.Duration is { } duration)
        {
            metrics.Requested(duration);
        }

        if (result.Outcome.Error is DeliveryOutcome.AddressNotAllowed or DeliveryOutcome.DnsFailed)
        {
            metrics.Refused(result.Outcome.Error);
            LogRefused(logger, webhook.Id, message.Id, OutboundUrl.HostOf(request.Url), result.Outcome.Error);
        }

        return result;

        void Open(SecretValue secret)
        {
            keys.Add(WebhookSecret.KeyOf(secret));
            var text = secret.Reveal();
            secretTexts.Add(text);
            secretTexts.Add(text[WebhookSecret.Prefix.Length..]);
        }
    }

    // Spec 0058, "Record": the try is written only against the attempt count the pick read, so a try sent twice is recorded once.
    // sentTo is the URL the request went to: webhook is read again after it, and a member may have changed its url.
    private async Task RecordAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, StoredWebhook webhook, string sentTo, bool endpointExists, OpenMessage message, SendResult result,
        DateTimeOffset startedAt, OrganizationId? organizationId, CancellationToken cancellationToken)
    {
        var projectId = webhook.ProjectId;
        var outcome = result.Outcome;
        var now = time.GetUtcNow();
        var number = message.AttemptCount + 1;
        var durationMs = outcome.Duration is { } d ? (int)Math.Min(int.MaxValue, Math.Round(d.TotalMilliseconds)) : (int?)null;
        var automatic = message.NextTrigger is MessageStates.First or MessageStates.Retry;
        MessageState state;
        if (outcome.Status == DeliveryOutcome.Succeeded)
        {
            state = new MessageState(DeliveryOutcome.Succeeded, outcome.ResponseStatus, null, durationMs, null, null, now);
        }
        else if (automatic && !message.Test && outcome.Retryable && RetrySchedule.NextAttempt(number, message.CreatedAt, now, jitter.Next()) is { } next)
        {
            state = new MessageState(MessageStates.Retrying, outcome.ResponseStatus, outcome.Error, durationMs, next, MessageStates.Retry, null);
        }
        else
        {
            state = new MessageState(DeliveryOutcome.Failed, outcome.ResponseStatus, outcome.Error, durationMs, null, null, now);
        }

        if (!endpointExists
            || !await MessageStore.RecordAsync(connection, transaction, projectId, message.Id, message.AttemptCount, state, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var log = result.Log;
        await AttemptStore.InsertAsync(connection, transaction, projectId, message.Id, new AttemptRecord(
            number, message.NextTrigger, startedAt, durationMs, outcome.Status == DeliveryOutcome.Succeeded ? DeliveryOutcome.Succeeded : DeliveryOutcome.Failed,
            outcome.ResponseStatus, outcome.Error, WebhookUrl.Redacted(sentTo), log.RequestHeaders, log.ResponseHeaders, log.ResponseBody,
            log.ResponseTruncated, log.ResponseWithheld), cancellationToken).ConfigureAwait(false);
        metrics.Attempted(message.NextTrigger, outcome.Label);
        Done(webhook.Id, sentTo, message.Id, number, state, outcome);

        if (state.Status == MessageStates.Retrying)
        {
            await WebhookJobs.WakeLaterAsync(queue, connection, transaction, webhook.Id, projectId, organizationId, state.NextAttemptAt!.Value, cancellationToken).ConfigureAwait(false);
        }

        if (!EndpointHealth.Counts(message.Test, startedAt, webhook.HealthResetAt, outcome))
        {
            return;
        }

        var failingSince = EndpointHealth.After(webhook.FailingSince, startedAt, outcome);
        if (state.Status == DeliveryOutcome.Failed && EndpointHealth.TurnsOff(webhook.Enabled, failingSince, now, options.Value.DisableAfter))
        {
            await TurnOffAsync(connection, transaction, webhook, failingSince!.Value, outcome.Error, organizationId, now, cancellationToken).ConfigureAwait(false);
        }
        else if (failingSince != webhook.FailingSince)
        {
            await WebhookStore.UpdateAsync(connection, transaction, webhook with { FailingSince = failingSince }, cancellationToken).ConfigureAwait(false);
        }
    }

    // Spec 0058, AC-13: the endpoint turns itself off, its open messages are canceled, and the admins hear of it.
    private async Task TurnOffAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, StoredWebhook webhook, DateTimeOffset failingSince, string? lastError,
        OrganizationId? organizationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var off = webhook with
        {
            Enabled = false,
            DisabledReason = EndpointHealth.Failing,
            DisabledAt = now,
            DisabledNotifiedAt = null,
            FailingSince = failingSince,
            UpdatedAt = now,
        };
        await WebhookStore.UpdateAsync(connection, transaction, off, cancellationToken).ConfigureAwait(false);
        Canceled(await MessageStore.CancelOpenAsync(connection, transaction, webhook.ProjectId, webhook.Id, now, cancellationToken).ConfigureAwait(false));
        await outbox.WriteAsync(connection, transaction, WebhookDisabled.Definition, organizationId, webhook.ProjectId, null,
            new WebhookDisabled(webhook.Id, EndpointHealth.Failing, failingSince, lastError), now, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<(string Name, object? Value)> before = [("enabled", true), ("disabled_reason", null)];
        IReadOnlyList<(string Name, object? Value)> after = [("enabled", false), ("disabled_reason", EndpointHealth.Failing)];
        await audit.WriteAsync(connection, transaction, new AuditEntry(WebhookDisabled.Type, "webhook", webhook.Id.ToString(),
            AuditDiff.Of(before, after), organizationId, webhook.ProjectId, now), cancellationToken).ConfigureAwait(false);
        await queue.EnqueueAsync(connection, transaction, WebhookJobs.NotifyDisabled, new NotifyDisabledPayload(webhook.Id, webhook.ProjectId, now, lastError),
            new EnqueueOptions
            {
                DedupeKey = string.Create(CultureInfo.InvariantCulture, $"webhooks.notify_disabled:{webhook.Id}:{now.ToUnixTimeMilliseconds()}"),
                OrganizationId = organizationId,
                ProjectId = webhook.ProjectId,
            },
            cancellationToken).ConfigureAwait(false);
        metrics.Disabled();
        LogDisabled(logger, webhook.Id, webhook.ProjectId, failingSince);
    }

    private async Task TryReleaseAsync(WebhookId webhookId, ProjectId projectId, Guid token)
    {
        try
        {
            await using var connection = await database.OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
            await WebhooksSql.UseProjectAsync(connection, transaction, projectId, CancellationToken.None).ConfigureAwait(false);
            await LaneStore.ReleaseAsync(connection, transaction, projectId, webhookId, token, CancellationToken.None).ConfigureAwait(false);
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (NpgsqlException)
        {
            // The lease runs out on its own; the job's retry or the sweep takes the lane again.
        }
    }

    private void Canceled(int count)
    {
        for (var i = 0; i < count; i++)
        {
            metrics.Finished(DeliveryOutcome.Canceled);
        }
    }

    private void Done(WebhookId webhookId, string sentTo, WebhookMessageId messageId, int number, MessageState state, DeliveryOutcome outcome)
    {
        if (state.Status != MessageStates.Retrying)
        {
            metrics.Finished(outcome.Label);
        }

        var host = Uri.TryCreate(sentTo, UriKind.Absolute, out var url) ? OutboundUrl.HostOf(url) : "";
        if (outcome.Status == DeliveryOutcome.Succeeded)
        {
            LogSucceeded(logger, webhookId, messageId, number, host, outcome.ResponseStatus);
        }
        else if (outcome.ResponseStatus is { } status)
        {
            LogFailed(logger, webhookId, messageId, number, host, outcome.Label, status, state.Status);
        }
        else
        {
            LogFailedNoAnswer(logger, webhookId, messageId, number, host, outcome.Label, state.Status);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Webhook {WebhookId} message {MessageId} try {Number} to {Host} succeeded with {ResponseStatus}")]
    private static partial void LogSucceeded(ILogger logger, WebhookId webhookId, WebhookMessageId messageId, int number, string host, int? responseStatus);

    [LoggerMessage(Level = LogLevel.Information, Message = "Webhook {WebhookId} message {MessageId} try {Number} to {Host} ended {Outcome} ({ResponseStatus}); the message is {Status}")]
    private static partial void LogFailed(ILogger logger, WebhookId webhookId, WebhookMessageId messageId, int number, string host, string outcome, int responseStatus, string status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Webhook {WebhookId} message {MessageId} try {Number} to {Host} ended {Outcome} with no answer; the message is {Status}")]
    private static partial void LogFailedNoAnswer(ILogger logger, WebhookId webhookId, WebhookMessageId messageId, int number, string host, string outcome, string status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook {WebhookId} message {MessageId}: the outbound guard refused {Host} ({Reason})")]
    private static partial void LogRefused(ILogger logger, WebhookId webhookId, WebhookMessageId messageId, string host, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook {WebhookId} of project {ProjectId} turned itself off: no success since {FailingSince}")]
    private static partial void LogDisabled(ILogger logger, WebhookId webhookId, ProjectId projectId, DateTimeOffset failingSince);

    [LoggerMessage(Level = LogLevel.Information, Message = "Webhook {WebhookId}: the lane's lease ran out during a send; the try is recorded and the lane stops")]
    private static partial void LogLeaseLost(ILogger logger, WebhookId webhookId);
}
