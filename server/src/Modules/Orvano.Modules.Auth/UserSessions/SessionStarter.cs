using System.Net;
using Microsoft.Extensions.DependencyInjection;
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
using Orvano.Modules.Auth.UserSessions.Identify;
using Orvano.Modules.Auth.UserSessions.Tokens;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.UserSessions;

/// <summary>A session start's answer, or the problem that stopped it.</summary>
internal sealed record SessionStart(UserTokensBody? Tokens, ProblemResult? Problem);

/// <summary>A session written in the caller's transaction, waiting for its commit (<see cref="SessionStarter.StartInAsync"/>).</summary>
/// <param name="Session">The new session row.</param>
/// <param name="Access">Its signed access token, or <see langword="null"/> in a dry run.</param>
/// <param name="Refresh">Its refresh token.</param>
/// <param name="Evicted">The sessions ended at the cap to make room.</param>
/// <param name="Now">The time of the start.</param>
internal sealed record UserSessionStart(UserSession Session, AccessToken? Access, RefreshToken Refresh, IReadOnlyList<UserSessionId> Evicted, DateTimeOffset Now);

/// <summary>
/// The one call every sign in method ends in (spec 0016, "Start a session"): a server key's
/// <c>user.create_session</c>, and spec 0018's password sign up, sign in and reset. Under the project's wall, in the
/// lock order of the spec: the project hold, the user row (<c>FOR UPDATE</c>, so starts for one user take turns and the
/// cap holds), the user's email tokens (spec 0018), the user's sessions, then the signing key.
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
    [FromKeyedServices(RejectionLimiter.UserTokens)] RejectionLimiter limiter,
    IOptions<AuthOptions> options,
    AuthMetrics metrics,
    TimeProvider time,
    ILogger<SessionStarter> logger)
{
    /// <summary>Starts a session in a transaction of its own (spec 0016).</summary>
    public async Task<SessionStart> StartAsync(ProjectId projectId, OrganizationId organizationId, UserId userId, string method, IPAddress? ip, string? userAgent, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return new SessionStart(null, ProjectGone(projectId));
        }

        var user = await UserSessionRows.ReadUserAsync(connection, transaction, userId, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return new SessionStart(null, UserNotFound(userId));
        }

        var started = await StartInAsync(connection, transaction, organizationId, user, method, ip, userAgent, now, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        Completed(started);
        return new SessionStart(Body(started, user), null);
    }

    /// <summary>
    /// Starts a session in the caller's transaction (spec 0018), so a new user or a new password commits with the
    /// session the answer promises, or neither does. The caller has set the wall, held the project and locked
    /// <paramref name="user"/> <c>FOR UPDATE</c>; after its commit it calls <see cref="Completed"/>.
    /// </summary>
    public async Task<UserSessionStart> StartInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OrganizationId organizationId, User user,
        string method, IPAddress? ip, string? userAgent, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        var settings = options.Value.UserSessions;
        var projectId = user.ProjectId;
        var evicted = new List<UserSessionId>();

        // Spec 0027, AC-7: a blocked user starts no session. Thrown before any eviction or write, so the caller's
        // transaction rolls back whole, and the token or link that got here stays as it was.
        if (user.Blocked)
        {
            if (!dryRun.Active)
            {
                metrics.SignInRefused(SignInRefusals.UserBlocked);
                LogBlocked(logger, user.Id, projectId);
            }

            throw new ApiException(AuthErrors.UserBlocked, "The app's operator blocked this account.");
        }

        // At the cap, the sessions least recently refreshed go first, so the new one fits.
        var existing = await UserSessionRows.LockUserSessionsAsync(connection, transaction, user.Id, cancellationToken).ConfigureAwait(false);
        foreach (var old in existing.Take(Math.Max(0, existing.Count - settings.MaxPerUser + 1)))
        {
            await UserSessionRows.DeleteAsync(connection, transaction, old.Id, cancellationToken).ConfigureAwait(false);
            await UserSessionRows.WriteEndedAsync(outbox, audit, connection, transaction, organizationId, projectId, old.Id, user.Id, EndReasons.Evicted, now, cancellationToken).ConfigureAwait(false);
            evicted.Add(old.Id);
        }

        var key = await keys.EnsureCurrentAsync(connection, transaction, projectId, organizationId, now, cancellationToken).ConfigureAwait(false);

        var refreshToken = RefreshToken.Generate();
        var session = new UserSession
        {
            Id = UserSessionId.New(),
            ProjectId = projectId,
            UserId = user.Id,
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

        // Spec 0027, AC-15: rides on user_session.created (a named exception), updated_at untouched.
        await UserSessionRows.SetLastSignInAsync(connection, transaction, user.Id, now, cancellationToken).ConfigureAwait(false);
        user.SignedIn(now);
        await OAuth.UserIdentityStore.LoadAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);

        AccessToken? access = null;
        if (!dryRun.Active && key is not null)
        {
            var privateKey = await signer.OpenAsync(protector, projectId, key, cancellationToken).ConfigureAwait(false);
            limiter.Remember(refreshToken.Hash);
            limiter.Remember(AccessTokenCheck.LimiterKeyOf(projectId, key.Id));
            access = AccessTokenIssuer.Sign(privateKey, key.Id, projectId, user.Id, session.Id, user.Labels, now, settings.AccessTokenLifetime);
        }

        return new UserSessionStart(session, access, refreshToken, evicted, now);
    }

    /// <summary>Counts and logs a start after its transaction committed. Nothing in a dry run.</summary>
    public void Completed(UserSessionStart started)
    {
        ArgumentNullException.ThrowIfNull(started);
        if (dryRun.Active)
        {
            return;
        }

        var session = started.Session;
        metrics.UserSessionStarted(session.SignInMethod);
        metrics.UserSessionsEnded(EndReasons.Evicted, started.Evicted.Count);
        foreach (var id in started.Evicted)
        {
            LogEnded(logger, id, session.UserId, EndReasons.Evicted);
        }

        LogStarted(logger, session.Id, session.UserId, session.ProjectId);
    }

    /// <summary>The token body of a start: both tokens <see langword="null"/> in a dry run.</summary>
    public UserTokensBody Body(UserSessionStart started, User user)
    {
        ArgumentNullException.ThrowIfNull(started);
        return Body(started.Access, dryRun.Active ? null : started.Refresh, started.Session, user, started.Now, options.Value.UserSessions);
    }

    /// <summary>The problem for a project deleted under a request.</summary>
    public static ProblemResult ProjectGone(ProjectId projectId) => ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");

    /// <summary>
    /// Makes sure the project has a current signing key, in a short transaction of its own (spec 0018, "Signing key
    /// first"), so a key is never made inside a long user transaction nor rolled back with a refused sign up. Skipped
    /// in a dry run. Answers <see langword="false"/> when the project is gone.
    /// </summary>
    public async Task<bool> EnsureSigningKeyAsync(ProjectId projectId, OrganizationId organizationId, CancellationToken cancellationToken)
    {
        if (dryRun.Active)
        {
            return true;
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await keys.EnsureCurrentAsync(connection, transaction, projectId, organizationId, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>The token body: both tokens <see langword="null"/> in a dry run.</summary>
    public static UserTokensBody Body(AccessToken? access, RefreshToken? refresh, UserSession session, User user, DateTimeOffset now, AuthOptions.UserSessionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var expiresAt = access?.ExpiresAt ?? DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() + (long)settings.AccessTokenLifetime.TotalSeconds);
        return new UserTokensBody(access?.Token, "Bearer", (long)settings.AccessTokenLifetime.TotalSeconds, expiresAt,
            access is null ? null : refresh?.Reveal(), UserSessionBody.From(session, settings.IdleTimeout), UserBody.From(user));
    }

    /// <summary>Whether <paramref name="exception"/> is the blocked user refusal <see cref="StartInAsync"/> throws (spec 0027, AC-7).</summary>
    public static bool IsBlocked(ApiException exception) => exception?.Definition == AuthErrors.UserBlocked;

    public static ProblemResult UserNotFound(UserId userId) => AuthErrors.UserNotFound.Problem($"The project has no user with the ID {userId}.");

    [LoggerMessage(Level = LogLevel.Information, Message = "Started the session {SessionId} for the user {UserId} in the project {ProjectId}")]
    private static partial void LogStarted(ILogger logger, UserSessionId sessionId, UserId userId, ProjectId projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refused a session for the blocked user {UserId} in the project {ProjectId}")]
    private static partial void LogBlocked(ILogger logger, UserId userId, ProjectId projectId);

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

    /// <summary>Spec 0018: a password reset ended every session of the user.</summary>
    public const string PasswordReset = "password_reset";

    /// <summary>Spec 0018: a password change ended the user's other sessions.</summary>
    public const string PasswordChanged = "password_changed";

    /// <summary>Spec 0021: a passwordless sign in cleared a password set before the email was proven, ending every older session. Spec 0027: also an admin clearing the password.</summary>
    public const string PasswordCleared = "password_cleared";

    /// <summary>Spec 0027: a server key or console member set the user's password.</summary>
    public const string PasswordSet = "password_set";

    /// <summary>Spec 0027: a server key or console member blocked the user.</summary>
    public const string Blocked = "blocked";
}

/// <summary>The <c>reason</c> tag of <c>orvano.auth.sign_in_refusals</c> (spec 0027).</summary>
internal static class SignInRefusals
{
    public const string UserBlocked = "user_blocked";
    public const string MethodDisabled = "method_disabled";
    public const string SignUpDisabled = "sign_up_disabled";
}
