using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Persistence;
using Orvano.Modules.Email.Sends;
using Orvano.Modules.Email.Smtp;
using Orvano.Modules.Email.Templates;

namespace Orvano.Modules.Email.AuthEmails;

/// <summary>
/// <c>email.send_auth</c> (spec 0017, "Send an auth email", AC-13 and AC-14), at least once, in three steps: transaction
/// A records the row and reads what the send needs; the SMTP conversation runs outside any transaction; transaction B
/// writes the outcome. The project is held in both transactions, never across the send.
/// </summary>
internal sealed partial class SendAuthEmailJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    ISecretProtector secrets,
    SmtpSettingsReader reader,
    SmtpSender sender,
    EmailMetrics metrics,
    IOptions<EmailOptions> options,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    ILogger<SendAuthEmailJob> logger) : IJobHandler<SendAuthEmailPayload>
{
    public const string NotConfigured = "SMTP is not configured for this project or instance.";
    public const string Expired = "The email expired before it could be sent.";
    public const string PasswordUnreadable = "The saved SMTP password can no longer be read. Save it again.";
    public const string LastTryFailed = "The email could not be finished on its last try.";

    /// <summary>How long the outcome of an attempt may take to write, whether or not the job was canceled meanwhile.</summary>
    public static readonly TimeSpan RecordTimeout = TimeSpan.FromSeconds(5);

    public async Task HandleAsync(JobContext<SendAuthEmailPayload> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        try
        {
            await RunAsync(job, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (job.Attempt >= EmailJobs.SendAuth.Options.MaxAttempts
            && exception is not JobRetryException
            && !(cancellationToken.IsCancellationRequested && lifetime.ApplicationStopping.IsCancellationRequested))
        {
            // The last try: whatever ended it, the row never stays queued. A clean stop gives the try back instead.
            await GiveUpAsync(job.Payload).ConfigureAwait(false);
            throw;
        }
    }

    private async Task RunAsync(JobContext<SendAuthEmailPayload> job, CancellationToken cancellationToken)
    {
        var payload = job.Payload;
        if (!TemplateKinds.TryParse(payload.Kind, out var kind))
        {
            throw new PermanentJobException($"'{payload.Kind}' is not an auth email kind.");
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var prepared = await PrepareAsync(connection, payload, kind, cancellationToken).ConfigureAwait(false);
        if (prepared is null)
        {
            return;
        }

        // Outside any transaction: open the link or code, render, send.
        SealedVariables variables;
        try
        {
            var opened = await secrets.UnprotectAsync(SecretScope.ForProject(payload.ProjectId), EmailJobs.VariablesPurpose,
                Convert.FromBase64String(payload.Sealed), payload.EmailId.ToString(), cancellationToken).ConfigureAwait(false);
            variables = JsonSerializer.Deserialize(opened.Reveal(), EmailJsonContext.Default.SealedVariables)
                ?? throw new PermanentJobException("The sealed variables are empty.");
        }
        catch (SecretProtectionException)
        {
            // The project's key is gone, so the project is being deleted; its rows go with it.
            return;
        }

        var (settings, content, appName) = prepared.Value;
        var started = Stopwatch.GetTimestamp();
        SmtpFailure? failure;
        var endpoint = await reader.OpenAsync(settings, cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            failure = new SmtpFailure(PasswordUnreadable, false, SmtpStep.Authenticate, null);
        }
        else
        {
            var values = SampleValues.Values(kind, appName, payload.To, variables.Link ?? variables.Code ?? "",
                ExpiresIn.Minutes(payload.RequestedAt, payload.ExpiresAt));
            var rendered = TemplateRenderer.Render(content.Subject, content.Html, content.Text, values);
            var message = MessageBuilder.Build(SendNames.FromName(settings, appName), settings.Settings.FromAddress, payload.To, rendered,
                MessageBuilder.AuthMessageId(payload.EmailId, settings.Settings.FromAddress), time.GetUtcNow());
            failure = await sender.SendAsync(endpoint, message, cancellationToken).ConfigureAwait(false);
        }

        var duration = Stopwatch.GetElapsedTime(started);
        // The server may have the message by now, so a stop of this job no longer stops the write of its outcome.
        using var recording = new CancellationTokenSource(RecordTimeout);
        var retry = await RecordAsync(connection, job, failure, duration, recording.Token).ConfigureAwait(false);
        if (retry is { } wait)
        {
            throw new JobRetryException(wait);
        }
    }

    /// <summary>
    /// Transaction A: hold the project, add the row (once), lock it, and read the settings, the template and the
    /// project's name. <see langword="null"/> ends the job: the project is gone, the row is final, or it was just
    /// marked failed (no settings, or expired).
    /// </summary>
    private async Task<(EffectiveSettings Settings, TemplateContent Content, string AppName)?> PrepareAsync(
        NpgsqlConnection connection,
        SendAuthEmailPayload payload,
        Contracts.AuthEmailKind kind,
        CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await EmailMessageStore.InsertQueuedAsync(connection, transaction, payload.EmailId, payload.ProjectId, payload.Kind, payload.To,
            payload.UserId, payload.RequestedAt, cancellationToken).ConfigureAwait(false);
        var row = await EmailMessageStore.LockAsync(connection, transaction, payload.EmailId, cancellationToken).ConfigureAwait(false);
        if (row is null || row.Status != EmailStatus.Queued)
        {
            return null;
        }

        var now = time.GetUtcNow();
        var settings = await EffectiveSmtp.ReadAsync(connection, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false);
        string? final = null;
        if (settings is null)
        {
            final = NotConfigured;
        }
        else if (now >= payload.ExpiresAt)
        {
            final = row.Error is { } last ? SmtpFailure.Clean($"{Expired} The last error: {last}") : Expired;
        }

        if (final is not null)
        {
            await EmailMessageStore.UpdateAsync(connection, transaction, payload.EmailId, EmailStatus.Failed, row.Attempts, final, now, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            metrics.Sent(payload.Kind, "failed", TimeSpan.Zero);
            LogGaveUp(logger, payload.EmailId, payload.Kind, settings is null ? "no SMTP settings" : "expired");
            return null;
        }

        var stored = await AuthTemplateStore.ReadAsync(connection, transaction, payload.ProjectId, kind, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        var project = await projects.FindAsync(payload.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return null;
        }

        return (settings!, stored?.Content ?? BuiltInTemplates.For(kind), project.Name);
    }

    /// <summary>
    /// Transaction B: hold the project, lock the row and write the attempt. Answers the wait before the next try when
    /// the row stays <c>queued</c>, else <see langword="null"/>.
    /// </summary>
    private async Task<TimeSpan?> RecordAsync(
        NpgsqlConnection connection,
        JobContext<SendAuthEmailPayload> job,
        SmtpFailure? failure,
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        var payload = job.Payload;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var row = await EmailMessageStore.LockAsync(connection, transaction, payload.EmailId, cancellationToken).ConfigureAwait(false);
        if (row is null || row.Status != EmailStatus.Queued)
        {
            return null;
        }

        var now = time.GetUtcNow();
        var attempts = row.Attempts + 1;
        if (failure is null)
        {
            await EmailMessageStore.UpdateAsync(connection, transaction, payload.EmailId, EmailStatus.Sent, attempts, null, now, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            metrics.Sent(payload.Kind, "sent", duration);
            LogSent(logger, payload.EmailId, payload.Kind, payload.ProjectId);
            return null;
        }

        var wait = RetryPlan.After(attempts);
        var final = failure.Permanent
            || attempts >= options.Value.Send.MaxAttempts
            || now + wait >= payload.ExpiresAt
            || job.Attempt >= EmailJobs.SendAuth.Options.MaxAttempts;
        await EmailMessageStore.UpdateAsync(connection, transaction, payload.EmailId, final ? EmailStatus.Failed : EmailStatus.Queued, attempts,
            failure.Text, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        metrics.Sent(payload.Kind, final ? "failed" : "retry", duration);
        LogFailed(logger, payload.EmailId, attempts, failure.Step, failure.StatusCode, final);
        return final ? null : wait;
    }

    /// <summary>The job's last try ended in an error: marks the row <c>failed</c>, on a connection and a time limit of its own.</summary>
    private async Task GiveUpAsync(SendAuthEmailPayload payload)
    {
        using var limit = new CancellationTokenSource(RecordTimeout);
        await using var connection = await database.OpenConnectionAsync(limit.Token).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(limit.Token).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, payload.ProjectId, limit.Token).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, payload.ProjectId, limit.Token).ConfigureAwait(false))
        {
            return;
        }

        var row = await EmailMessageStore.LockAsync(connection, transaction, payload.EmailId, limit.Token).ConfigureAwait(false);
        if (row is null || row.Status != EmailStatus.Queued)
        {
            return;
        }

        await EmailMessageStore.UpdateAsync(connection, transaction, payload.EmailId, EmailStatus.Failed, row.Attempts, LastTryFailed, time.GetUtcNow(), limit.Token).ConfigureAwait(false);
        await transaction.CommitAsync(limit.Token).ConfigureAwait(false);
        metrics.Sent(payload.Kind, "failed", TimeSpan.Zero);
        LogGaveUp(logger, payload.EmailId, payload.Kind, "the last try ended in an error");
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Sent auth email {EmailId} ({Kind}) for project {ProjectId}")]
    private static partial void LogSent(ILogger logger, Wire.Ids.EmailId emailId, string kind, Wire.Ids.ProjectId projectId);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Auth email {EmailId} attempt {Attempts} failed while {Step} (SMTP status {StatusCode}); final: {Final}")]
    private static partial void LogFailed(ILogger logger, Wire.Ids.EmailId emailId, int attempts, SmtpStep step, int? statusCode, bool final);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Auth email {EmailId} ({Kind}) failed without a send: {Reason}")]
    private static partial void LogGaveUp(ILogger logger, Wire.Ids.EmailId emailId, string kind, string reason);
}
