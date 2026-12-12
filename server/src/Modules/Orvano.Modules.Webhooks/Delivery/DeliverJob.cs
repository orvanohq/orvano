using System.Text;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Outbound;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Webhooks.Endpoints;
using Orvano.Modules.Webhooks.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>
/// <c>webhooks.deliver</c> (spec 0057, "Deliver"): transaction A holds the project and reads the message and its
/// endpoint; the secrets open and the request goes out with no transaction open; transaction B records the outcome
/// only if the message is still <c>pending</c>. A second run of the same message (a lost lease) sends the same
/// <c>webhook-id</c> and body.
/// </summary>
internal sealed partial class DeliverJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    ISecretProtector secrets,
    WebhookSender sender,
    WebhooksMetrics metrics,
    TimeProvider time,
    ILogger<DeliverJob> logger) : IJobHandler<DeliverPayload>
{
    public async Task HandleAsync(JobContext<DeliverPayload> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var (messageId, projectId) = (job.Payload.MessageId, job.Payload.ProjectId);
        PendingMessage message;
        StoredWebhook webhook;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            if (await MessageStore.FindAsync(connection, transaction, projectId, messageId, cancellationToken).ConfigureAwait(false) is not { Status: "pending" } found)
            {
                return;
            }

            if (await WebhookStore.FindAsync(connection, transaction, projectId, found.EndpointId, forUpdate: false, cancellationToken).ConfigureAwait(false) is not { } endpoint)
            {
                return;
            }

            if (!endpoint.Webhook.Enabled)
            {
                var canceled = new DeliveryOutcome(DeliveryOutcome.Canceled, null, DeliveryOutcome.EndpointDisabled, null);
                await FinishAsync(connection, transaction, projectId, messageId, canceled, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                Done(endpoint.Webhook, messageId, canceled);
                return;
            }

            // Commit releases the hold: a project deleted during the send leaves transaction B nothing to update.
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            (message, webhook) = (found, endpoint.Webhook);
        }

        var outcome = await SendAsync(message, webhook, cancellationToken).ConfigureAwait(false);
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            var recorded = await FinishAsync(connection, transaction, projectId, messageId, outcome, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (recorded)
            {
                Done(webhook, messageId, outcome);
            }
        }
    }

    private async Task<DeliveryOutcome> SendAsync(PendingMessage message, StoredWebhook webhook, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var keys = new List<byte[]>(2);
        try
        {
            var scope = SecretScope.ForProject(webhook.ProjectId);
            var context = webhook.Id.ToString();
            keys.Add(WebhookSecret.KeyOf(await secrets.UnprotectAsync(scope, WebhookSecret.Purpose, webhook.Secret, context, cancellationToken).ConfigureAwait(false)));
            if (webhook.LivePreviousUntil(now) is not null && webhook.PreviousSecret is { } previous)
            {
                keys.Add(WebhookSecret.KeyOf(await secrets.UnprotectAsync(scope, WebhookSecret.Purpose, previous, context, cancellationToken).ConfigureAwait(false)));
            }
        }
        catch (SecretProtectionException)
        {
            return DeliveryOutcome.Fail(DeliveryOutcome.SecretUnavailable);
        }

        var body = Encoding.UTF8.GetBytes(message.Body);
        var timestamp = now.ToUnixTimeSeconds();
        var id = message.Id.ToString();
        var request = new WebhookRequest(new Uri(webhook.Url), id, timestamp, WebhookSigner.Sign(id, timestamp, body, keys), body);
        var outcome = await sender.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (outcome.Duration is { } duration)
        {
            metrics.Requested(duration);
        }

        if (outcome.Error is DeliveryOutcome.AddressNotAllowed or DeliveryOutcome.DnsFailed)
        {
            metrics.Refused(outcome.Error);
            LogRefused(logger, webhook.Id, message.Id, OutboundUrl.HostOf(request.Url), outcome.Error);
        }

        return outcome;
    }

    private Task<bool> FinishAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookMessageId messageId,
        DeliveryOutcome outcome, CancellationToken cancellationToken) =>
        MessageStore.FinishAsync(connection, transaction, projectId, messageId, outcome.Status, outcome.ResponseStatus, outcome.Error,
            outcome.Duration is { } d ? (int)Math.Min(int.MaxValue, Math.Round(d.TotalMilliseconds)) : null, time.GetUtcNow(), cancellationToken);

    private void Done(StoredWebhook webhook, WebhookMessageId messageId, DeliveryOutcome outcome)
    {
        metrics.Finished(outcome.Label);
        var host = Uri.TryCreate(webhook.Url, UriKind.Absolute, out var url) ? OutboundUrl.HostOf(url) : "";
        if (outcome.Status == DeliveryOutcome.Succeeded)
        {
            LogSucceeded(logger, webhook.Id, messageId, host, outcome.ResponseStatus);
        }
        else if (outcome.ResponseStatus is { } status)
        {
            LogFailed(logger, webhook.Id, messageId, host, outcome.Label, status);
        }
        else
        {
            LogFailedNoAnswer(logger, webhook.Id, messageId, host, outcome.Label);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Webhook {WebhookId} message {MessageId} to {Host} succeeded with {ResponseStatus}")]
    private static partial void LogSucceeded(ILogger logger, WebhookId webhookId, WebhookMessageId messageId, string host, int? responseStatus);

    [LoggerMessage(Level = LogLevel.Information, Message = "Webhook {WebhookId} message {MessageId} to {Host} ended {Outcome} ({ResponseStatus})")]
    private static partial void LogFailed(ILogger logger, WebhookId webhookId, WebhookMessageId messageId, string host, string outcome, int responseStatus);

    [LoggerMessage(Level = LogLevel.Information, Message = "Webhook {WebhookId} message {MessageId} to {Host} ended {Outcome} with no answer")]
    private static partial void LogFailedNoAnswer(ILogger logger, WebhookId webhookId, WebhookMessageId messageId, string host, string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook {WebhookId} message {MessageId}: the outbound guard refused {Host} ({Reason})")]
    private static partial void LogRefused(ILogger logger, WebhookId webhookId, WebhookMessageId messageId, string host, string reason);
}
