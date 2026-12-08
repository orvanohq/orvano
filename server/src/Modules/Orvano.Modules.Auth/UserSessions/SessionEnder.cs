using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users.Admin;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.UserSessions;

/// <summary>
/// Ends sessions before they expire (spec 0016, "Sign out"): one by its ID, or every session of a user in the project.
/// Each deleted row writes its own <c>user_session.ended</c> with its audit row in the same transaction, so the next
/// request with its access token is refused. Ending nothing writes nothing.
/// </summary>
internal sealed class SessionEnder(
    NpgsqlDataSource database,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    IdempotencyClaim idempotency,
    IDryRunContext dryRun,
    AuthMetrics metrics,
    TimeProvider time,
    ILogger<SessionEnder> logger)
{
    /// <summary>Ends one session of the user.</summary>
    public async Task EndOneAsync(ProjectId projectId, OrganizationId organizationId, UserSessionId sessionId, UserId userId, string reason, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var ended = await UserSessionRows.DeleteAsync(connection, transaction, sessionId, cancellationToken).ConfigureAwait(false);
        if (ended)
        {
            await UserSessionRows.WriteEndedAsync(outbox, audit, connection, transaction, organizationId, projectId, sessionId, userId, reason, now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        }

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        Count(ended ? [sessionId] : [], userId, reason);
    }

    /// <summary>
    /// Ends every session of the user in the project. With <paramref name="requireUser"/>, answers <c>user.not_found</c>
    /// for a user the project does not have.
    /// </summary>
    public async Task<ProblemResult?> EndAllAsync(ProjectId projectId, OrganizationId organizationId, UserId userId, string reason, bool requireUser, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (requireUser && await UserSessionRows.ReadUserAsync(connection, transaction, userId, forUpdate: true, cancellationToken).ConfigureAwait(false) is null)
        {
            return SessionStarter.UserNotFound(userId);
        }

        var ended = await UserSessionRows.DeleteAllAsync(connection, transaction, userId, cancellationToken).ConfigureAwait(false);
        foreach (var sessionId in ended)
        {
            await UserSessionRows.WriteEndedAsync(outbox, audit, connection, transaction, organizationId, projectId, sessionId, userId, reason, now, cancellationToken).ConfigureAwait(false);
        }

        if (ended.Count == 0)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        }

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        Count(ended, userId, reason);
        return null;
    }

    private void Count(List<UserSessionId> ended, UserId userId, string reason)
    {
        if (dryRun.Active)
        {
            return;
        }

        metrics.UserSessionsEnded(reason, ended.Count);
        if (reason == EndReasons.EndedByServer && ended.Count > 0)
        {
            // Spec 0027: a key or a console member ending a user's sessions is an admin change.
            metrics.UserChanged(UserChangeNames.SessionsEnded);
        }

        foreach (var sessionId in ended)
        {
            SessionStarter.LogEnded(logger, sessionId, userId, reason);
        }
    }
}
