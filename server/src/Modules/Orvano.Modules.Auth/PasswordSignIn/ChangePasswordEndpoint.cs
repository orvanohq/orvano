using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.Passwords;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.SignIn;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Modules.Auth.UserSessions.Identify;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.PasswordSignIn;

/// <summary>
/// <c>auth.change_password</c> (spec 0018, "Change"): the signed in user replaces their password. The new password
/// passes the whole policy before the attempt is counted or any hash runs; the attempt is counted in the failure lock of
/// the user's stored email, shared with sign in; every other session of the user ends, and the caller's keeps working.
/// </summary>
internal static partial class ChangePasswordEndpoint
{
    public static async Task<Results<NoContent, ProblemResult>> HandleAsync(
        ChangePasswordRequest request,
        HttpContext context,
        TenantContextHolder tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        PasswordPolicy policy,
        Security.AuthLimiter limiter,
        Security.SecuritySettingsCache security,
        PasswordHashGate hashes,
        UserSignInThrottle throttle,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        AuthMetrics metrics,
        TimeProvider time,
        ILogger<PasswordEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        if (context.Features.Get<UserCaller>() is not { } caller)
        {
            return PlatformErrors.AuthForbidden.Problem("Only a signed in user may change their password.");
        }

        var (projectId, organizationId) = UserEndpoints.Tenant(tenant);

        // Spec 0026, AC-4: a change is a sign in attempt for the address, counted before any read, the lock and the hash.
        if (await limiter.CheckAsync(projectId, Security.AuthLimitNames.SignInPerIp, null, tenant.ClientIp, null, cancellationToken).ConfigureAwait(false) is { } limited)
        {
            return limited;
        }

        var user = await ReadAsync(database, projectId, caller.UserId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return CredentialErrors.SessionEnded.Problem("This access token's session has ended. Sign in again.");
        }

        if (user.PasswordHash is not { } stored || user.EmailNormalized is not { } emailNormalized)
        {
            return AuthErrors.PasswordNotSet.Problem("This user has no password to change.");
        }

        var rules = await security.GetAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (await policy.CheckAsync(request.NewPassword, user.Email, rules.PasswordMinLength, rules.BreachedPasswordCheck, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return PasswordFlow.Refused("new_password", refusal);
        }

        var emailKey = UserSignInThrottle.KeyFor(emailNormalized);
        var reservation = await throttle.ReserveAsync(projectId, emailKey, cancellationToken).ConfigureAwait(false);
        if (reservation is Reservation.Locked locked)
        {
            return SessionEndpoints.Throttled(locked.RetryAfter);
        }

        var ip = tenant.ClientIp?.ToString() ?? "unknown";
        if (reservation is Reservation.Counted { LockedNow: true })
        {
            LogLocked(logger, user.Id, ip);
        }

        string hash;
        try
        {
            if (!(await hashes.VerifyAsync(request.CurrentPassword, stored, cancellationToken).ConfigureAwait(false)).Valid)
            {
                LogWrongCurrent(logger, user.Id, ip);
                return WrongCurrent();
            }

            hash = await hashes.HashAsync(request.NewPassword, cancellationToken).ConfigureAwait(false);
        }
        catch (AuthBusyException)
        {
            return SessionEndpoints.Busy();
        }

        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(projectId);
        }

        var current = await UserSessionRows.ReadUserAsync(connection, transaction, user.Id, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (current is null || current.PasswordHash != stored)
        {
            // A reset or another change committed between the verify and the lock: the verified password is gone.
            return WrongCurrent();
        }

        current.SetPassword(hash, now);
        await UserSessionRows.UpdateCredentialsAsync(connection, transaction, current, cancellationToken).ConfigureAwait(false);
        var ended = await UserSessionRows.DeleteAllButAsync(connection, transaction, current.Id, caller.SessionId, cancellationToken).ConfigureAwait(false);
        foreach (var sessionId in ended)
        {
            await UserSessionRows.WriteEndedAsync(outbox, audit, connection, transaction, organizationId, projectId, sessionId, current.Id,
                EndReasons.PasswordChanged, now, cancellationToken).ConfigureAwait(false);
        }

        await UserChanges.PasswordChangedAsync(outbox, audit, connection, transaction, organizationId, current, UserChanges.ReasonChange, ended.Count, now, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);

        // The current password was proven: clear the count, also in a dry run (as sign in does).
        await throttle.ClearAsync(projectId, emailKey, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            metrics.UserPasswordChanged(UserChanges.ReasonChange);
            metrics.UserSessionsEnded(EndReasons.PasswordChanged, ended.Count);
            foreach (var sessionId in ended)
            {
                SessionStarter.LogEnded(logger, sessionId, current.Id, EndReasons.PasswordChanged);
            }

            LogChanged(logger, current.Id, ended.Count);
        }

        return ApiResults.NoContent();
    }

    private static ProblemResult WrongCurrent() =>
        AuthErrors.UserCurrentPasswordWrong.Problem("The current password is wrong.");

    private static async Task<User?> ReadAsync(NpgsqlDataSource database, ProjectId projectId, UserId userId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var user = await UserSessionRows.ReadUserAsync(connection, transaction, userId, forUpdate: false, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return user;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The user {UserId} changed their password; {Ended} other sessions ended")]
    private static partial void LogChanged(ILogger logger, UserId userId, int ended);

    [LoggerMessage(Level = LogLevel.Information, Message = "A password change failed for the user {UserId} from {Ip}: the current password is wrong")]
    private static partial void LogWrongCurrent(ILogger logger, UserId userId, string ip);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Too many password checks failed for the user {UserId} from {Ip}: the email is locked for one window")]
    private static partial void LogLocked(ILogger logger, UserId userId, string ip);
}
