using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Email.AuthEmails;
using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Smtp;
using Orvano.Modules.Email.Templates;

namespace Orvano.Modules.Email.AccountEmails;

/// <summary>
/// <c>email.send_account</c> (spec 0024, AC-7), at least once, in spec 0017's three steps without the project wall and
/// hold: transaction A records the row, reads the settings and asks Auth whether the link is still the live one; the
/// SMTP conversation runs outside any transaction; transaction B writes the outcome.
/// </summary>
internal sealed partial class SendAccountEmailJob(
    NpgsqlDataSource database,
    IAccountEmailLinks links,
    ISecretProtector secrets,
    SmtpSettingsReader reader,
    SmtpSender sender,
    EmailMetrics metrics,
    IOptions<EmailOptions> options,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    ILogger<SendAccountEmailJob> logger) : IJobHandler<SendAccountEmailPayload>
{
    public const string NotCurrent = "Not sent: the link was replaced, used or revoked.";
    public const string LinkUnreadable = "The link could not be read.";

    public async Task HandleAsync(JobContext<SendAccountEmailPayload> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        try
        {
            await RunAsync(job, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (job.Attempt >= EmailJobs.SendAccount.Options.MaxAttempts
            && exception is not JobRetryException
            && !(cancellationToken.IsCancellationRequested && lifetime.ApplicationStopping.IsCancellationRequested))
        {
            // The last try: whatever ended it, the row never stays queued. A clean stop gives the try back instead.
            await GiveUpAsync(job.Payload).ConfigureAwait(false);
            throw;
        }
    }

    private async Task RunAsync(JobContext<SendAccountEmailPayload> job, CancellationToken cancellationToken)
    {
        var payload = job.Payload;
        if (!AccountEmailKinds.TryParse(payload.Kind, out var kind))
        {
            throw new PermanentJobException($"'{payload.Kind}' is not an account email kind.");
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var settings = await PrepareAsync(connection, payload, cancellationToken).ConfigureAwait(false);
        if (settings is null)
        {
            return;
        }

        // Outside any transaction: open the link, render, send.
        string link;
        try
        {
            var opened = await secrets.UnprotectAsync(SecretScope.Instance, EmailJobs.AccountVariablesPurpose,
                Convert.FromBase64String(payload.Sealed), payload.EmailId.ToString(), cancellationToken).ConfigureAwait(false);
            link = JsonSerializer.Deserialize(opened.Reveal(), EmailJsonContext.Default.SealedLink)?.Link
                ?? throw new JsonException("The sealed link is empty.");
        }
        catch (Exception exception) when (exception is SecretProtectionException or FormatException or JsonException)
        {
            await RecordAsync(connection, job, new SmtpFailure(LinkUnreadable, true, SmtpStep.Send, null), TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
            return;
        }

        var started = Stopwatch.GetTimestamp();
        SmtpFailure? failure;
        var endpoint = await reader.OpenAsync(settings, cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            failure = new SmtpFailure(SendAuthEmailJob.PasswordUnreadable, false, SmtpStep.Authenticate, null);
        }
        else
        {
            var rendered = AccountTemplates.Render(kind, payload.To, link, payload.OrganizationName, payload.InviterName, payload.Role,
                ExpiresIn.Minutes(payload.RequestedAt, payload.ExpiresAt), payload.Webhook);
            var message = MessageBuilder.Build(settings.FromName, settings.FromAddress, payload.To, rendered,
                MessageBuilder.AuthMessageId(payload.EmailId, settings.FromAddress), time.GetUtcNow());
            failure = await sender.SendAsync(endpoint, message, cancellationToken).ConfigureAwait(false);
        }

        var duration = Stopwatch.GetElapsedTime(started);
        // The server may have the message by now, so a stop of this job no longer stops the write of its outcome.
        using var recording = new CancellationTokenSource(SendAuthEmailJob.RecordTimeout);
        var retry = await RecordAsync(connection, job, failure, duration, recording.Token).ConfigureAwait(false);
        if (retry is { } wait)
        {
            throw new JobRetryException(wait);
        }
    }

    /// <summary>
    /// Transaction A: add the row (once), lock it, read the settings and ask whether the link is still current.
    /// <see langword="null"/> ends the job: the row is gone or final, or it was just marked failed (no settings,
    /// expired, or the link is no longer the live one).
    /// </summary>
    private async Task<SmtpSettings?> PrepareAsync(NpgsqlConnection connection, SendAccountEmailPayload payload, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AccountMessageStore.InsertQueuedAsync(connection, transaction, payload, cancellationToken).ConfigureAwait(false);
        var row = await AccountMessageStore.LockAsync(connection, transaction, payload.EmailId, cancellationToken).ConfigureAwait(false);
        if (row is null || row.Status != EmailStatus.Queued)
        {
            return null;
        }

        var now = time.GetUtcNow();
        var settings = await SmtpSettingsStore.ReadAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        string? final = null;
        string? reason = null;
        if (settings is null)
        {
            (final, reason) = (SendAuthEmailJob.NotConfigured, "no SMTP settings");
        }
        else if (now >= payload.ExpiresAt)
        {
            (final, reason) = (row.Error is { } last ? SmtpFailure.Clean($"{SendAuthEmailJob.Expired} The last error: {last}") : SendAuthEmailJob.Expired, "expired");
        }
        else if (payload.Kind != AccountEmailKinds.WebhookDisabled && !await links.IsCurrentAsync(payload.EmailId, cancellationToken).ConfigureAwait(false))
        {
            // Auth's own code on its own connection; this transaction touches only email.account_messages.
            (final, reason) = (NotCurrent, "link not current");
        }

        if (final is not null)
        {
            await AccountMessageStore.UpdateAsync(connection, transaction, payload.EmailId, EmailStatus.Failed, row.Attempts, final, now, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            metrics.Sent(AccountEmailKinds.MetricKind(payload.Kind), "failed", TimeSpan.Zero);
            LogGaveUp(logger, payload.EmailId, payload.Kind, reason!);
            return null;
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return settings;
    }

    /// <summary>
    /// Transaction B: lock the row and write the attempt. Answers the wait before the next try when the row stays
    /// <c>queued</c>, else <see langword="null"/>.
    /// </summary>
    private async Task<TimeSpan?> RecordAsync(
        NpgsqlConnection connection,
        JobContext<SendAccountEmailPayload> job,
        SmtpFailure? failure,
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        var payload = job.Payload;
        var metricKind = AccountEmailKinds.MetricKind(payload.Kind);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await AccountMessageStore.LockAsync(connection, transaction, payload.EmailId, cancellationToken).ConfigureAwait(false);
        if (row is null || row.Status != EmailStatus.Queued)
        {
            return null;
        }

        var now = time.GetUtcNow();
        var attempts = row.Attempts + 1;
        if (failure is null)
        {
            await AccountMessageStore.UpdateAsync(connection, transaction, payload.EmailId, EmailStatus.Sent, attempts, null, now, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            metrics.Sent(metricKind, "sent", duration);
            LogSent(logger, payload.EmailId, payload.Kind);
            return null;
        }

        var wait = RetryPlan.After(attempts);
        var final = failure.Permanent
            || attempts >= options.Value.Send.MaxAttempts
            || now + wait >= payload.ExpiresAt
            || job.Attempt >= EmailJobs.SendAccount.Options.MaxAttempts;
        await AccountMessageStore.UpdateAsync(connection, transaction, payload.EmailId, final ? EmailStatus.Failed : EmailStatus.Queued, attempts,
            failure.Text, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        metrics.Sent(metricKind, final ? "failed" : "retry", duration);
        LogFailed(logger, payload.EmailId, attempts, failure.Step, failure.StatusCode, final);
        return final ? null : wait;
    }

    /// <summary>The job's last try ended in an error: marks the row <c>failed</c>, on a connection and a time limit of its own.</summary>
    private async Task GiveUpAsync(SendAccountEmailPayload payload)
    {
        using var limit = new CancellationTokenSource(SendAuthEmailJob.RecordTimeout);
        await using var connection = await database.OpenConnectionAsync(limit.Token).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(limit.Token).ConfigureAwait(false);
        var row = await AccountMessageStore.LockAsync(connection, transaction, payload.EmailId, limit.Token).ConfigureAwait(false);
        if (row is null || row.Status != EmailStatus.Queued)
        {
            return;
        }

        await AccountMessageStore.UpdateAsync(connection, transaction, payload.EmailId, EmailStatus.Failed, row.Attempts, SendAuthEmailJob.LastTryFailed, time.GetUtcNow(), limit.Token).ConfigureAwait(false);
        await transaction.CommitAsync(limit.Token).ConfigureAwait(false);
        metrics.Sent(AccountEmailKinds.MetricKind(payload.Kind), "failed", TimeSpan.Zero);
        LogGaveUp(logger, payload.EmailId, payload.Kind, "the last try ended in an error");
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Sent account email {EmailId} ({Kind})")]
    private static partial void LogSent(ILogger logger, Wire.Ids.EmailId emailId, string kind);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Account email {EmailId} attempt {Attempts} failed while {Step} (SMTP status {StatusCode}); final: {Final}")]
    private static partial void LogFailed(ILogger logger, Wire.Ids.EmailId emailId, int attempts, SmtpStep step, int? statusCode, bool final);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Account email {EmailId} ({Kind}) failed without a send: {Reason}")]
    private static partial void LogGaveUp(ILogger logger, Wire.Ids.EmailId emailId, string kind, string reason);
}
