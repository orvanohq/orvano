using System.Globalization;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.UserSessions.Identify;
using Orvano.Modules.Auth.UserSessions.Tokens;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.UserSessions;

/// <summary>A refresh's answer, or the problem that stopped it.</summary>
internal sealed record SessionRefresh(UserTokensBody? Tokens, ProblemResult? Problem);

/// <summary>
/// Swaps a refresh token for a new pair (spec 0016, "Refresh"). The session row is locked <c>FOR UPDATE</c> and the
/// clock read only after the lock, so two refreshes never both rotate: the current token rotates; the previous token
/// within the grace gets back the token that rotation gave; the previous token after the grace ends the session. A
/// normal rotation writes no event and no audit row (a named exception).
/// </summary>
internal sealed partial class SessionRefresher(
    NpgsqlDataSource database,
    UserSessionLookup lookup,
    IProjectDirectory projects,
    SigningKeyStore keys,
    SigningKeySigner signer,
    ISecretProtector protector,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    IDryRunContext dryRun,
    [FromKeyedServices(RejectionLimiter.UserTokens)] RejectionLimiter limiter,
    IOptions<AuthOptions> options,
    AuthMetrics metrics,
    TimeProvider time,
    ILogger<SessionRefresher> logger)
{
    /// <summary>The purpose the grace token is protected under.</summary>
    public const string GracePurpose = "auth.refresh_grace";

    private const string Rotate = """
        UPDATE auth.user_sessions
        SET previous_token_hash = refresh_token_hash, refresh_token_hash = $2, rotated_at = $3, grace_token = $4, last_refreshed_at = $3
        WHERE id = $1
        """;

    public async Task<SessionRefresh> RefreshAsync(AnonymousProject project, string? text, TenantContextHolder tenant, IPAddress? clientIp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(tenant);
        try
        {
            return await RotateAsync(project, text, tenant, clientIp, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IdentifyStage.IsDatabaseFailure(exception))
        {
            // Like the access token stage (AC-6): a database that cannot be reached answers 503, never 500.
            var level = DatabaseFailures.LevelOf(exception);
            LogRefreshFailed(logger, level, exception);
            return new SessionRefresh(null, PlatformErrors.ServiceUnavailable.Problem("The refresh token could not be checked.")
                .WithHeader(ApiHeaders.RetryAfter, "5"));
        }
    }

    private async Task<SessionRefresh> RotateAsync(AnonymousProject project, string? text, TenantContextHolder tenant, IPAddress? clientIp, CancellationToken cancellationToken)
    {
        if (!RefreshToken.TryParse(text, out var token))
        {
            // A wrong form costs no database read, and the limiter neither checks nor counts it.
            return Refused(AuthErrors.RefreshTokenInvalid.Problem("The refresh token does not have the form of an Orvano refresh token."), "refresh_invalid");
        }

        if (!limiter.Allows(clientIp, token.Hash))
        {
            return Refused(CredentialErrors.TokenLookupsLimited.Problem("Too many unknown tokens from this address. Wait and try again.")
                .WithHeader(ApiHeaders.RetryAfter, limiter.SecondsToWindowEnd().ToString(CultureInfo.InvariantCulture)), "limited");
        }

        var hash = token.Hash;
        var found = await lookup.FindByRefreshHashAsync(hash, cancellationToken).ConfigureAwait(false);
        if (found is null || found.ProjectId != project.ProjectId)
        {
            limiter.Rejected(clientIp, token.Hash);
            return Refused(Invalid(), "refresh_invalid");
        }

        var settings = options.Value.UserSessions;
        var (projectId, organizationId) = (project.ProjectId, project.OrganizationId);
        tenant.Set(new Actor(ActorType.User, found.UserId.Value, null), organizationId, projectId);

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return Refused(ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists."), "refresh_invalid");
        }

        var session = await UserSessionRows.ReadSessionAsync(connection, transaction, found.SessionId, forUpdate: true, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        if (session is null)
        {
            return Refused(Invalid(), "refresh_invalid");
        }

        if (session.IsExpired(now, settings.IdleTimeout))
        {
            return Refused(CredentialErrors.SessionEnded.Problem("This session passed its idle or absolute limit. Sign in again."), "session_ended");
        }

        RefreshToken? answer;
        var grace = false;
        if (hash.AsSpan().SequenceEqual(session.RefreshTokenHash))
        {
            answer = RefreshToken.Generate();
            if (!dryRun.Active)
            {
                var graceToken = await protector.ProtectAsync(SecretScope.ForProject(projectId), GracePurpose, new SecretValue(answer.Reveal()), session.Id.ToString(), cancellationToken).ConfigureAwait(false);
                await using var rotate = new NpgsqlCommand(Rotate, connection, transaction);
                rotate.Parameters.Add(UserSessionRows.Uuid(session.Id.Value));
                rotate.Parameters.Add(new NpgsqlParameter { Value = answer.Hash, NpgsqlDbType = NpgsqlDbType.Bytea });
                rotate.Parameters.Add(UserSessionRows.Time(now));
                rotate.Parameters.Add(new NpgsqlParameter { Value = graceToken, NpgsqlDbType = NpgsqlDbType.Bytea });
                await rotate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                session.PreviousTokenHash = session.RefreshTokenHash;
                session.RefreshTokenHash = answer.Hash;
                session.RotatedAt = now;
                session.LastRefreshedAt = now;
            }
        }
        else if (session.PreviousTokenHash is { } previous && hash.AsSpan().SequenceEqual(previous))
        {
            if (session.RotatedAt is { } rotatedAt && now < rotatedAt + settings.RefreshReuseGrace)
            {
                answer = await OpenGraceAsync(projectId, session, cancellationToken).ConfigureAwait(false);
                if (answer is null)
                {
                    return Refused(Invalid(), "refresh_invalid");
                }

                grace = true;
            }
            else
            {
                // Reuse after the grace is what theft looks like: the whole session ends.
                await UserSessionRows.DeleteAsync(connection, transaction, session.Id, cancellationToken).ConfigureAwait(false);
                await UserSessionRows.WriteEndedAsync(outbox, audit, connection, transaction, organizationId, projectId, session.Id, session.UserId, EndReasons.RefreshTokenReused, now, cancellationToken).ConfigureAwait(false);
                await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
                if (!dryRun.Active)
                {
                    metrics.UserSessionsEnded(EndReasons.RefreshTokenReused, 1);
                    LogReused(logger, session.Id, session.UserId, projectId);
                }

                return Refused(AuthErrors.RefreshTokenReused.Problem("An old refresh token of this session came back after the grace period, so the session was ended."), "refresh_reused");
            }
        }
        else
        {
            return Refused(Invalid(), "refresh_invalid");
        }

        var user = await UserSessionRows.ReadUserAsync(connection, transaction, session.UserId, forUpdate: false, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Refused(Invalid(), "refresh_invalid");
        }

        await OAuth.UserIdentityStore.LoadAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);

        var key = await keys.EnsureCurrentAsync(connection, transaction, projectId, organizationId, now, cancellationToken).ConfigureAwait(false);
        AccessToken? access = null;
        if (!dryRun.Active && key is not null)
        {
            var privateKey = await signer.OpenAsync(protector, projectId, key, cancellationToken).ConfigureAwait(false);
            limiter.Remember(AccessTokenCheck.LimiterKeyOf(projectId, key.Id));
            access = AccessTokenIssuer.Sign(privateKey, key.Id, projectId, session.UserId, session.Id, user.Labels, now, settings.AccessTokenLifetime);
        }

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            limiter.Remember(hash);
            limiter.Remember(answer.Hash);
            metrics.UserSessionRefreshed(grace);
        }

        return new SessionRefresh(SessionStarter.Body(access, dryRun.Active ? null : answer, session, user, now, settings), null);
    }

    /// <summary>The token the last rotation gave, opened from <c>grace_token</c>; <see langword="null"/> when there is none or it cannot be opened.</summary>
    private async Task<RefreshToken?> OpenGraceAsync(ProjectId projectId, UserSession session, CancellationToken cancellationToken)
    {
        if (session.GraceToken is not { } protectedToken)
        {
            return null;
        }

        try
        {
            var opened = await protector.UnprotectAsync(SecretScope.ForProject(projectId), GracePurpose, protectedToken, session.Id.ToString(), cancellationToken).ConfigureAwait(false);
            return RefreshToken.TryParse(opened.Reveal(), out var token) ? token : null;
        }
        catch (SecretProtectionException exception)
        {
            LogGraceUnreadable(logger, session.Id, exception.Reason.ToString());
            return null;
        }
    }

    private SessionRefresh Refused(ProblemResult problem, string reason)
    {
        metrics.UserTokenRejected(reason);
        return new SessionRefresh(null, problem);
    }

    private static ProblemResult Invalid() => AuthErrors.RefreshTokenInvalid.Problem("No session has this refresh token, or it belongs to another project.");

    [LoggerMessage(Level = LogLevel.Warning, Message = "A refresh token of the session {SessionId} (user {UserId}, project {ProjectId}) came back after the grace; ended the session")]
    private static partial void LogReused(ILogger logger, UserSessionId sessionId, UserId userId, ProjectId projectId);

    [LoggerMessage(Message = "A refresh token could not be checked; answering service.unavailable")]
    private static partial void LogRefreshFailed(ILogger logger, LogLevel level, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The grace token of the session {SessionId} could not be opened ({Reason})")]
    private static partial void LogGraceUnreadable(ILogger logger, UserSessionId sessionId, string reason);
}
