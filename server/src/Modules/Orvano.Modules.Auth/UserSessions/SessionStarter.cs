using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions.Tokens;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.UserSessions;

/// <summary>A session start's answer, or the problem that stopped it.</summary>
internal sealed record SessionStart(UserTokensBody? Tokens, ProblemResult? Problem);

/// <summary>
/// The one call every sign in method ends in (spec 0016, "Start a session"): a server key's
/// <c>user.create_session</c> today, features 20 to 24 later. One transaction under the project's wall, in the lock
/// order of the spec: the project hold, the user row (<c>FOR UPDATE</c>, so starts for one user take turns and the cap
/// holds), the user's sessions, then the signing key.
/// </summary>
internal sealed partial class SessionStarter(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    SigningKeyStore keys,
    SigningKeySigner signer,
    ISecretProtector protector,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    IDryRunContext dryRun,
    IOptions<AuthOptions> options,
    AuthMetrics metrics,
    TimeProvider time,
    ILogger<SessionStarter> logger)
{
    public async Task<SessionStart> StartAsync(ProjectId projectId, OrganizationId organizationId, UserId userId, string method, IPAddress? ip, string? userAgent, CancellationToken cancellationToken)
    {
        var settings = options.Value.UserSessions;
        var now = time.GetUtcNow();
        var evicted = new List<UserSessionId>();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return new SessionStart(null, ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists."));
        }

        var user = await UserSessionRows.ReadUserAsync(connection, transaction, userId, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return new SessionStart(null, UserNotFound(userId));
        }

        // At the cap, the sessions least recently refreshed go first, so the new one fits.
        var existing = await UserSessionRows.LockUserSessionsAsync(connection, transaction, userId, cancellationToken).ConfigureAwait(false);
        foreach (var old in existing.Take(Math.Max(0, existing.Count - settings.MaxPerUser + 1)))
        {
            await UserSessionRows.DeleteAsync(connection, transaction, old.Id, cancellationToken).ConfigureAwait(false);
            await UserSessionRows.WriteEndedAsync(outbox, audit, connection, transaction, organizationId, projectId, old.Id, userId, EndReasons.Evicted, now, cancellationToken).ConfigureAwait(false);
            evicted.Add(old.Id);
        }

        var key = await keys.EnsureCurrentAsync(connection, transaction, projectId, organizationId, now, cancellationToken).ConfigureAwait(false);

        var refreshToken = RefreshToken.Generate();
        var session = new UserSession
        {
            Id = UserSessionId.New(),
            ProjectId = projectId,
            UserId = userId,
            RefreshTokenHash = refreshToken.Hash,
            SignInMethod = method,
            Ip = ip,
            UserAgent = SessionStartFields.UserAgent(userAgent),
            CreatedAt = now,
            LastRefreshedAt = now,
            ExpiresAt = now + settings.Lifetime,
        };
        await UserSessionRows.InsertAsync(connection, transaction, session, cancellationToken).ConfigureAwait(false);
        await UserSessionRows.WriteCreatedAsync(outbox, audit, connection, transaction, organizationId, session, cancellationToken).ConfigureAwait(false);

        AccessToken? access = null;
        if (!dryRun.Active && key is not null)
        {
            var privateKey = await signer.OpenAsync(protector, projectId, key, cancellationToken).ConfigureAwait(false);
            access = AccessTokenIssuer.Sign(privateKey, key.Id, projectId, userId, session.Id, now, settings.AccessTokenLifetime);
        }

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            metrics.UserSessionStarted(method);
            metrics.UserSessionsEnded(EndReasons.Evicted, evicted.Count);
            foreach (var id in evicted)
            {
                LogEnded(logger, id, userId, EndReasons.Evicted);
            }

            LogStarted(logger, session.Id, userId, projectId);
        }

        return new SessionStart(Body(access, dryRun.Active ? null : refreshToken, session, user, now, settings), null);
    }

    /// <summary>The token body: both tokens <see langword="null"/> in a dry run.</summary>
    public static UserTokensBody Body(AccessToken? access, RefreshToken? refresh, UserSession session, User user, DateTimeOffset now, AuthOptions.UserSessionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var expiresAt = access?.ExpiresAt ?? DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() + (long)settings.AccessTokenLifetime.TotalSeconds);
        return new UserTokensBody(access?.Token, "Bearer", (long)settings.AccessTokenLifetime.TotalSeconds, expiresAt,
            access is null ? null : refresh?.Reveal(), UserSessionBody.From(session, settings.IdleTimeout), UserBody.From(user));
    }

    public static ProblemResult UserNotFound(UserId userId) => AuthErrors.UserNotFound.Problem($"The project has no user with the ID {userId}.");

    [LoggerMessage(Level = LogLevel.Information, Message = "Started the session {SessionId} for the user {UserId} in the project {ProjectId}")]
    private static partial void LogStarted(ILogger logger, UserSessionId sessionId, UserId userId, ProjectId projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ended the session {SessionId} of the user {UserId} ({Reason})")]
    internal static partial void LogEnded(ILogger logger, UserSessionId sessionId, UserId userId, string reason);
}

/// <summary>The reasons a session ends before it expires (spec 0016, <c>user_session.ended</c>).</summary>
internal static class EndReasons
{
    public const string SignedOut = "signed_out";
    public const string SignedOutEverywhere = "signed_out_everywhere";
    public const string EndedByServer = "ended_by_server";
    public const string RefreshTokenReused = "refresh_token_reused";
    public const string Evicted = "evicted";
}
