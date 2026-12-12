using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Email.AuthEmails;
using Orvano.Modules.Email.Persistence;
using Orvano.Modules.Email.Topics;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.Sends;

/// <summary>What the dispatch decided.</summary>
internal enum DispatchOutcome
{
    /// <summary>Dispatched now or before: go on with the batches.</summary>
    Proceed,

    /// <summary>Gone, canceled, ended, or canceled just now: the job ends.</summary>
    Stop,
}

/// <summary>
/// The dispatch of spec 0056 (AC-11), the first step of every <c>email.expand_send</c> run whose send has no
/// <c>dispatched_at</c>: waits for <c>send_at</c>, gives up 24 hours after it, checks the creator through
/// <see cref="IActorStanding"/> on Projects' own connection, recounts a topic and checks the limit for its growth, then
/// records the dispatch (no event, a named exception) or cancels the send with its event and audit row.
/// </summary>
internal sealed partial class SendDispatch(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IActorStanding standing,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    IOptions<EmailOptions> options,
    EmailMetrics metrics,
    TimeProvider time,
    ILogger<SendDispatch> logger)
{
    /// <summary>How long after <c>send_at</c> a send may still start.</summary>
    public static readonly TimeSpan Lateness = TimeSpan.FromHours(24);

    public const string TooLateError = "The send could not start within 24 hours of its time.";
    public const string KeyRevokedError = "The key that made this send was revoked.";
    public const string MemberLostError = "The member who made this send can no longer send.";
    public const string FunctionGoneError = "The function that made this send was deleted.";
    public const string LimitError = "The daily sending limit was reached when this send was due.";
    public const string FailedError = "The send could not be started.";

    public async Task<DispatchOutcome> RunAsync(ExpandSendPayload payload, OrganizationId? organization, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);

        // 1. The short read.
        SendRecord? send;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var read = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await EmailSql.UseProjectAsync(connection, read, payload.ProjectId, cancellationToken).ConfigureAwait(false);
            if (!await projects.HoldAsync(connection, read, payload.ProjectId, cancellationToken).ConfigureAwait(false))
            {
                return DispatchOutcome.Stop;
            }

            send = await SendStore.FindAsync(connection, read, payload.SendId, "", cancellationToken).ConfigureAwait(false);
            await read.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (send is null || send.CanceledAt is not null || send.Expanded)
        {
            return DispatchOutcome.Stop;
        }

        if (send.DispatchedAt is not null)
        {
            return DispatchOutcome.Proceed;
        }

        var now = time.GetUtcNow();
        if (now < send.SendAt)
        {
            // A clock step between processes: come back at the send's time.
            throw new JobRetryException(send.SendAt - now);
        }

        if (now > send.SendAt + Lateness)
        {
            await CancelAsync(payload, organization, SendCancel.TooLate, TooLateError, cancellationToken).ConfigureAwait(false);
            return DispatchOutcome.Stop;
        }

        // 2. The creator, on Projects' own connection. A throw fails this attempt; it is never a yes.
        var type = send.CreatedByType switch
        {
            "api_key" => ActorType.ApiKey,
            "function" => ActorType.Function,
            _ => ActorType.Account,
        };
        var mayStill = await standing.StillMayAsync(payload.ProjectId, type, send.CreatedById, ApiScopes.EmailWrite, "developer", cancellationToken)
            .ConfigureAwait(false);
        if (!mayStill)
        {
            await CancelAsync(payload, organization, SendCancel.CreatorLostAccess, type switch { ActorType.ApiKey => KeyRevokedError, ActorType.Function => FunctionGoneError, _ => MemberLostError }, cancellationToken)
                .ConfigureAwait(false);
            return DispatchOutcome.Stop;
        }

        // 3. The send lock, then the row: the same order as a send's creation; a cancel takes only the row.
        await using var write = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await write.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(write, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(write, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return DispatchOutcome.Stop;
        }

        await EmailSql.LockAsync(write, transaction, SendStore.LockName(payload.ProjectId), cancellationToken).ConfigureAwait(false);
        var locked = await SendStore.FindAsync(write, transaction, payload.SendId, "FOR UPDATE", cancellationToken).ConfigureAwait(false);
        if (locked is null || locked.CanceledAt is not null || locked.Expanded)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return DispatchOutcome.Stop;
        }

        if (locked.DispatchedAt is not null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return DispatchOutcome.Proceed;
        }

        var estimated = locked.Estimated;
        if (locked.TopicId is { } topic)
        {
            var count = await SubscriptionStore.CountSnapshotAsync(write, transaction, topic, locked.SendAt, cancellationToken).ConfigureAwait(false);
            if (count > locked.Estimated)
            {
                // The topic grew: check the limit again for this send's growth, the other sends at their stored estimates.
                var window = await SendStore.WindowAsync(write, transaction, payload.ProjectId, locked.SendAt, locked.Id, cancellationToken).ConfigureAwait(false);
                if (DailyLimit.Refusal(window, locked.SendAt, count, options.Value.Sending.DailyRecipientLimit, sendNow: false) is not null)
                {
                    await CancelLockedAsync(write, transaction, locked, organization, payload.ProjectId, SendCancel.LimitReached, LimitError, cancellationToken)
                        .ConfigureAwait(false);
                    return DispatchOutcome.Stop;
                }
            }

            estimated = count;
        }

        var at = time.GetUtcNow();
        await SendStore.DispatchAsync(write, transaction, locked.Id, estimated, at, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        LogDispatched(logger, locked.Id, payload.ProjectId, estimated);
        return DispatchOutcome.Proceed;
    }

    /// <summary>
    /// Cancels the send if it was never dispatched, in its own transaction (a dispatch check that said no, or the job's
    /// last attempt failing before dispatch). Answers whether it canceled.
    /// </summary>
    public async Task<bool> CancelAsync(ExpandSendPayload payload, OrganizationId? organization, string reason, string error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false);
        var locked = await SendStore.FindAsync(connection, transaction, payload.SendId, "FOR UPDATE", cancellationToken).ConfigureAwait(false);
        if (locked is null || locked.CanceledAt is not null || locked.DispatchedAt is not null || locked.Expanded)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        await CancelLockedAsync(connection, transaction, locked, organization, payload.ProjectId, reason, error, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task CancelLockedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SendRecord locked, OrganizationId? organization, ProjectId project,
        string reason, string error, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var before = locked.StatusAt(now, 0);
        await SendStore.CancelAsync(connection, transaction, locked.Id, error, now, cancellationToken).ConfigureAwait(false);
        await SendCancel.WriteAsync(connection, transaction, outbox, audit, organization, project, locked.Id, before, reason, now, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        metrics.Canceled(reason);
        LogCanceled(logger, locked.Id, project, reason);
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Send {SendId} in project {ProjectId} dispatched for an estimated {Estimated} recipients")]
    private static partial void LogDispatched(ILogger logger, EmailSendId sendId, ProjectId projectId, int estimated);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Send {SendId} in project {ProjectId} was canceled at dispatch ({Reason})")]
    private static partial void LogCanceled(ILogger logger, EmailSendId sendId, ProjectId projectId, string reason);
}
