using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Email.AuthEmails;
using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Persistence;
using Orvano.Modules.Email.Smtp;
using Orvano.Modules.Email.Topics;
using Orvano.Modules.Email.Unsubscribe;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.Sends;

/// <summary>
/// <c>email.send_message</c> (spec 0054, AC-15 and AC-16): one message of a send, in spec 0017's three steps. Step A
/// locks the row and decides whether to send at all (the send, the user's subscription for a topic, the settings, the
/// 24 hours from <c>send_at</c>, spec 0056); the SMTP conversation runs outside any transaction; step B writes the outcome.
/// </summary>
internal sealed partial class SendMessageJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    SmtpSettingsReader reader,
    SmtpSender sender,
    IKeyedHash hash,
    PublicUrl publicUrl,
    EmailMetrics metrics,
    IOptions<EmailOptions> options,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    ILogger<SendMessageJob> logger) : IJobHandler<SendMessagePayload>
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    public const string TooOld = "The email could not be sent within 24 hours.";
    public const string Unsubscribed = "The user unsubscribed before it was sent.";
    public const string TopicDeleted = "The topic was deleted before it was sent.";
    public const string BuildFailed = "The email could not be built from the send's content.";

    private const string Kind = "send";

    public async Task HandleAsync(JobContext<SendMessagePayload> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        try
        {
            await RunAsync(job, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (job.Attempt >= EmailJobs.SendMessage.Options.MaxAttempts
            && exception is not JobRetryException
            && !(cancellationToken.IsCancellationRequested && lifetime.ApplicationStopping.IsCancellationRequested))
        {
            // The last try: whatever ended it, the row never stays queued. A clean stop gives the try back instead.
            await GiveUpAsync(job.Payload).ConfigureAwait(false);
            throw;
        }
    }

    private async Task RunAsync(JobContext<SendMessagePayload> job, CancellationToken cancellationToken)
    {
        var payload = job.Payload;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var prepared = await PrepareAsync(connection, payload, cancellationToken).ConfigureAwait(false);
        if (prepared is null)
        {
            return;
        }

        var (send, content, settings, topic, row, appName) = prepared.Value;
        var started = Stopwatch.GetTimestamp();
        SmtpFailure? failure;
        var endpoint = await reader.OpenAsync(settings, cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            failure = new SmtpFailure(SendAuthEmailJob.PasswordUnreadable, false, SmtpStep.Authenticate, null);
        }
        else if (TryBuild(payload, send, content, settings, topic, row, appName) is { } message)
        {
            failure = await sender.SendAsync(endpoint, message, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // AC-15: a message that cannot be built never will be.
            failure = new SmtpFailure(BuildFailed, true, SmtpStep.Send, null);
        }

        var duration = Stopwatch.GetElapsedTime(started);
        // Spec 0056, AC-16: the recipient's address never reaches the stored error or a log line.
        if (failure is not null)
        {
            failure = failure with { Text = RecipientRedaction.Apply(failure.Text, row.To) };
        }

        // The server may have the message by now, so a stop of this job no longer stops the write of its outcome.
        using var recording = new CancellationTokenSource(SendAuthEmailJob.RecordTimeout);
        var retry = await RecordAsync(connection, job, send, failure, duration, recording.Token).ConfigureAwait(false);
        if (retry is { } wait)
        {
            throw new JobRetryException(wait);
        }
    }

    private MimeKit.MimeMessage? TryBuild(SendMessagePayload payload, SendRecord send, SendContentRecord content, EffectiveSettings settings, Topic? topic,
        LockedSendMessage row, string appName)
    {
        try
        {
            return Build(payload, send, content, settings, topic, row, appName);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogBuildFailed(logger, payload.EmailId, exception.GetType().Name);
            return null;
        }
    }

    private MimeKit.MimeMessage Build(SendMessagePayload payload, SendRecord send, SendContentRecord content, EffectiveSettings settings, Topic? topic,
        LockedSendMessage row, string appName)
    {
        var from = settings.Settings.FromAddress;
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["app_name"] = appName, ["email"] = row.To };
        MessageExtras extras;
        if (topic is not null)
        {
            var token = UnsubscribeToken.Create(hash, new UnsubscribeTarget(payload.ProjectId, topic.Id, row.UserId));
            values["topic_name"] = topic.Name;
            values["unsubscribe_url"] = $"{publicUrl.Origin}/console/unsubscribe/#token={token}";
            extras = new MessageExtras(send.ReplyTo, $"{publicUrl.Origin}/v1/email/unsubscribe?token={token}",
                $"{topic.Key}.{payload.ProjectId}.{EmailAddressRule.DomainOf(from)}");
        }
        else
        {
            extras = new MessageExtras(send.ReplyTo, null, null);
        }

        var rendered = SendContent.Render(send.IsTopicSend, content, values);
        return MessageBuilder.Build(SendNames.FromName(settings, appName), from, row.To, rendered, MessageBuilder.AuthMessageId(payload.EmailId, from),
            time.GetUtcNow(), extras);
    }

    /// <summary>
    /// Step A: hold the project, lock the row, and decide. <see langword="null"/> ends the job: the project, send or row
    /// is gone or final, or the row was just ended (skipped, no settings, too old).
    /// </summary>
    private async Task<(SendRecord Send, SendContentRecord Content, EffectiveSettings Settings, Topic? Topic, LockedSendMessage Row, string AppName)?> PrepareAsync(
        NpgsqlConnection connection,
        SendMessagePayload payload,
        CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var row = await EmailMessageStore.LockSendMessageAsync(connection, transaction, payload.EmailId, cancellationToken).ConfigureAwait(false);
        if (row is null || row.Status != EmailStatus.Queued)
        {
            return null;
        }

        var send = await SendStore.FindAsync(connection, transaction, payload.SendId, "", cancellationToken).ConfigureAwait(false);
        if (send is null)
        {
            return null;
        }

        var now = time.GetUtcNow();
        string? final = null;
        var status = EmailStatus.Failed;
        Topic? topic = null;
        if (send.IsTopicSend)
        {
            topic = send.TopicId is { } topicId
                ? await TopicStore.FindByIdAsync(connection, transaction, topicId, "FOR SHARE", cancellationToken).ConfigureAwait(false)
                : null;
            if (topic is null)
            {
                (final, status) = (TopicDeleted, EmailStatus.Skipped);
            }
            else if (!await SubscriptionStore.IsSubscribedAsync(connection, transaction, topic.Id, row.UserId, cancellationToken).ConfigureAwait(false))
            {
                (final, status) = (Unsubscribed, EmailStatus.Skipped);
            }
        }

        var settings = final is null ? await EffectiveSmtp.ReadAsync(connection, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false) : null;
        if (final is null && settings is null)
        {
            final = SendAuthEmailJob.NotConfigured;
        }
        else if (final is null && now > send.SendAt + Lifetime)
        {
            final = row.Error is { } last ? SmtpFailure.Clean($"{TooOld} The last error: {last}") : TooOld;
        }

        if (final is not null)
        {
            await EmailMessageStore.UpdateAsync(connection, transaction, payload.EmailId, status, row.Attempts, final, now, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            metrics.Sent(Kind, status == EmailStatus.Skipped ? "skipped" : "failed", TimeSpan.Zero);
            LogEnded(logger, payload.EmailId, status, final);
            return null;
        }

        var content = await SendStore.ContentAsync(connection, transaction, payload.SendId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        var project = await projects.FindAsync(payload.ProjectId, cancellationToken).ConfigureAwait(false);
        return project is null || content is null ? null : (send, content, settings!, topic, row, project.Name);
    }

    /// <summary>Step B: hold the project, lock the row and write the attempt. Answers the wait before the next try, else <see langword="null"/>.</summary>
    private async Task<TimeSpan?> RecordAsync(
        NpgsqlConnection connection,
        JobContext<SendMessagePayload> job,
        SendRecord send,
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

        var row = await EmailMessageStore.LockSendMessageAsync(connection, transaction, payload.EmailId, cancellationToken).ConfigureAwait(false);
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
            metrics.Sent(Kind, "sent", duration);
            LogSent(logger, payload.EmailId, payload.SendId);
            return null;
        }

        var wait = RetryPlan.After(attempts);
        var final = failure.Permanent
            || attempts >= options.Value.Send.MaxAttempts
            || now + wait >= send.SendAt + Lifetime
            || job.Attempt >= EmailJobs.SendMessage.Options.MaxAttempts;
        await EmailMessageStore.UpdateAsync(connection, transaction, payload.EmailId, final ? EmailStatus.Failed : EmailStatus.Queued, attempts,
            failure.Text, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        metrics.Sent(Kind, final ? "failed" : "retry", duration);
        LogFailed(logger, payload.EmailId, attempts, failure.Step, failure.StatusCode, final);
        return final ? null : wait;
    }

    /// <summary>The job's last try ended in an error: marks the row <c>failed</c>, on a connection and a time limit of its own.</summary>
    private async Task GiveUpAsync(SendMessagePayload payload)
    {
        using var limit = new CancellationTokenSource(SendAuthEmailJob.RecordTimeout);
        await using var connection = await database.OpenConnectionAsync(limit.Token).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(limit.Token).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, payload.ProjectId, limit.Token).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, payload.ProjectId, limit.Token).ConfigureAwait(false))
        {
            return;
        }

        var row = await EmailMessageStore.LockSendMessageAsync(connection, transaction, payload.EmailId, limit.Token).ConfigureAwait(false);
        if (row is null || row.Status != EmailStatus.Queued)
        {
            return;
        }

        await EmailMessageStore.UpdateAsync(connection, transaction, payload.EmailId, EmailStatus.Failed, row.Attempts, SendAuthEmailJob.LastTryFailed, time.GetUtcNow(), limit.Token).ConfigureAwait(false);
        await transaction.CommitAsync(limit.Token).ConfigureAwait(false);
        metrics.Sent(Kind, "failed", TimeSpan.Zero);
        LogEnded(logger, payload.EmailId, EmailStatus.Failed, SendAuthEmailJob.LastTryFailed);
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Sent email {EmailId} of send {SendId}")]
    private static partial void LogSent(ILogger logger, EmailId emailId, EmailSendId sendId);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Email {EmailId} attempt {Attempts} failed while {Step} (SMTP status {StatusCode}); final: {Final}")]
    private static partial void LogFailed(ILogger logger, EmailId emailId, int attempts, SmtpStep step, int? statusCode, bool final);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Email {EmailId} ended {Status} without a send: {Reason}")]
    private static partial void LogEnded(ILogger logger, EmailId emailId, string status, string reason);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "Email {EmailId} could not be built ({ExceptionType})")]
    private static partial void LogBuildFailed(ILogger logger, EmailId emailId, string exceptionType);
}
