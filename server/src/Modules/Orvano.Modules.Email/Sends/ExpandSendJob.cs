using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Email.AuthEmails;
using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Persistence;
using Orvano.Modules.Email.Topics;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.Sends;

/// <summary>
/// <c>email.expand_send</c> (spec 0054, AC-14): turns a send into one message row and one <c>email.send_message</c> job
/// per recipient, 500 users at a time in <c>user_id</c> order. Each batch reads its IDs in a short read, asks Auth for
/// the addresses, then in one transaction locks the send, reads the same range again and writes the rows for users in
/// both reads, so a rerun continues from <c>expanded_through</c> and never makes a second row. No event (a named exception).
/// </summary>
internal sealed partial class ExpandSendJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IEndUserDirectory users,
    IJobQueue queue,
    SendDispatch dispatch,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    ILogger<ExpandSendJob> logger) : IJobHandler<ExpandSendPayload>
{
    public const int BatchSize = 500;

    public async Task HandleAsync(JobContext<ExpandSendPayload> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        try
        {
            // Spec 0056, AC-11: every run of a send not yet dispatched dispatches first, before any message row.
            if (await dispatch.RunAsync(job.Payload, job.OrganizationId, cancellationToken).ConfigureAwait(false) == DispatchOutcome.Stop)
            {
                return;
            }

            await ExpandAsync(job.Payload, job.OrganizationId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (job.Attempt >= EmailJobs.ExpandSend.Options.MaxAttempts && exception is not PermanentJobException
            && !(cancellationToken.IsCancellationRequested && lifetime.ApplicationStopping.IsCancellationRequested))
        {
            // A clean stop's cancel is not a failure: the runner gives the try back and the next start goes on.
            // The last try: a send never dispatched is canceled (it never stays queued, and nothing checked its creator);
            // a dispatched one ends with what it has. No address reaches the error, and the log holds only the type.
            if (await dispatch.CancelAsync(job.Payload, job.OrganizationId, SendCancel.DispatchFailed, SendDispatch.FailedError, CancellationToken.None)
                    .ConfigureAwait(false))
            {
                LogGaveUp(logger, job.Payload.SendId, exception.GetType().Name);
                return;
            }

            var reason = exception switch
            {
                OperationCanceledException => "it ran out of time",
                NpgsqlException or PostgresException => "a database error",
                _ => "an unexpected error",
            };
            await FinishAsync(job.Payload, $"The send could not be fanned out: {reason}.", CancellationToken.None).ConfigureAwait(false);
            LogGaveUp(logger, job.Payload.SendId, exception.GetType().Name);
        }
    }

    private async Task ExpandAsync(ExpandSendPayload payload, OrganizationId? organization, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var total = 0;
        while (true)
        {
            // 1. The short read.
            SendRecord? send;
            List<Guid> ids;
            await using (var read = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
            {
                await EmailSql.UseProjectAsync(connection, read, payload.ProjectId, cancellationToken).ConfigureAwait(false);
                if (!await projects.HoldAsync(connection, read, payload.ProjectId, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                send = await SendStore.FindAsync(connection, read, payload.SendId, "", cancellationToken).ConfigureAwait(false);
                if (send is null || send.Expanded || send.CanceledAt is not null || send.DispatchedAt is null)
                {
                    return;
                }

                ids = await NextAsync(connection, read, send, send.ExpandedThrough, null, cancellationToken).ConfigureAwait(false);
                await read.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (ids.Count == 0)
            {
                await FinishAsync(payload, null, cancellationToken).ConfigureAwait(false);
                LogExpanded(logger, payload.SendId, total);
                return;
            }

            // 2. The addresses, on Auth's own connection.
            var found = (await users.FindRecipientsAsync(payload.ProjectId, [.. ids.Select(UserId.From)], cancellationToken).ConfigureAwait(false))
                .ToDictionary(r => r.UserId.Value);

            // 3. The write.
            await using var write = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await EmailSql.UseProjectAsync(connection, write, payload.ProjectId, cancellationToken).ConfigureAwait(false);
            if (!await projects.HoldAsync(connection, write, payload.ProjectId, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var locked = await SendStore.FindAsync(connection, write, payload.SendId, "FOR UPDATE", cancellationToken).ConfigureAwait(false);
            if (locked is null || locked.Expanded || locked.ExpandedThrough != send.ExpandedThrough)
            {
                // Another run moved it; read again from where it is now.
                await write.CommitAsync(cancellationToken).ConfigureAwait(false);
                if (locked is null || locked.Expanded)
                {
                    return;
                }

                continue;
            }

            var last = ids[^1];
            var again = (await NextAsync(connection, write, locked, locked.ExpandedThrough, last, cancellationToken).ConfigureAwait(false)).ToHashSet();
            var now = time.GetUtcNow();
            var skipped = 0;
            foreach (var id in ids)
            {
                if (!again.Contains(id) || !found.TryGetValue(id, out var user) || user.Blocked || string.IsNullOrEmpty(user.Email))
                {
                    // In a topic send, a user who left between the reads is simply not a recipient; anyone else is skipped.
                    if (!locked.IsTopicSend || again.Contains(id))
                    {
                        skipped++;
                    }

                    continue;
                }

                var emailId = EmailId.New();
                if (await EmailMessageStore.InsertSendMessageAsync(connection, write, emailId, payload.ProjectId, locked.Id, locked.TopicId, user.UserId, user.Email,
                        now, cancellationToken).ConfigureAwait(false))
                {
                    await queue.EnqueueAsync(connection, write, EmailJobs.SendMessage, new SendMessagePayload(emailId, payload.ProjectId, locked.Id),
                        new EnqueueOptions { DedupeKey = $"email.send_message:{emailId}", OrganizationId = organization, ProjectId = payload.ProjectId },
                        cancellationToken).ConfigureAwait(false);
                    total++;
                }
            }

            await SendStore.AdvanceAsync(connection, write, locked.Id, last, skipped, now, cancellationToken).ConfigureAwait(false);
            await write.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The next batch of recipient IDs after <paramref name="after"/> (through <paramref name="through"/> when given).</summary>
    private static Task<List<Guid>> NextAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SendRecord send, Guid? after, Guid? through,
        CancellationToken cancellationToken)
    {
        if (!send.IsTopicSend)
        {
            return SendStore.UserBatchAsync(connection, transaction, send.Id, after, through, BatchSize, cancellationToken);
        }

        // A topic that is gone has no subscribers left: the fan out ends.
        return send.TopicId is { } topic
            ? SubscriptionStore.SnapshotAsync(connection, transaction, topic, send.SendAt, after, through, BatchSize, cancellationToken)
            : Task.FromResult(new List<Guid>());
    }

    private async Task FinishAsync(ExpandSendPayload payload, string? error, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false);
        await SendStore.FinishAsync(connection, transaction, payload.SendId, error, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Send {SendId} fanned out to {Count} more messages")]
    private static partial void LogExpanded(ILogger logger, EmailSendId sendId, int count);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "Send {SendId} could not be dispatched or fanned out ({ExceptionType}) and was ended")]
    private static partial void LogGaveUp(ILogger logger, EmailSendId sendId, string exceptionType);
}
