using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.Passwords;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.SignIn;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.PasswordSignIn;

/// <summary>
/// <c>auth.sign_in_with_password</c> (spec 0018, "Sign in"): one Argon2id verify for every attempt (the dummy hash
/// when there is no user or no password), the same <c>401</c> for every failure, and no event or audit row for a
/// failure. Every attempt is counted first in the project's failure lock (<see cref="UserSignInThrottle"/>), so a
/// locked email is never hashed. After the user lock it checks the stored hash is still the one it verified, so a reset
/// that won a race is never undone.
/// </summary>
internal static partial class SignInEndpoint
{
    private const string UpgradeHash = "UPDATE auth.users SET password_hash = $2 WHERE id = $1 AND password_hash = $3";

    public static async Task<Results<Created<UserTokensBody>, ProblemResult>> HandleAsync(
        PasswordSignInRequest request,
        HttpContext context,
        TenantContextHolder tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        PasswordHashGate hashes,
        UserSignInThrottle throttle,
        Security.AuthLimiter limiter,
        SignInMethods.SignInGate methods,
        SessionStarter starter,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        AuthMetrics metrics,
        TimeProvider time,
        ILogger<PasswordEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        if (PasswordFlow.Anonymous(context, tenant) is not { } project)
        {
            return PasswordFlow.NoCredentials();
        }

        // Spec 0027, AC-13: the switch, from the cache, before anything counts.
        if (await methods.CheckMethodAsync(project.ProjectId, SignInMethods.SignInMethodNames.Password, cancellationToken).ConfigureAwait(false) is { } off)
        {
            return off;
        }

        // Spec 0026: the per address limit before the failure lock, so auth.rate_limited wins over auth.sign_in_throttled.
        if (await limiter.CheckAsync(project.ProjectId, Security.AuthLimitNames.SignInPerIp, null, tenant.ClientIp, null, cancellationToken).ConfigureAwait(false) is { } limited)
        {
            Count(metrics, dryRun, "rate_limited");
            return limited;
        }

        var ip = tenant.ClientIp?.ToString() ?? "unknown";
        var emailKey = UserSignInThrottle.KeyFor(request.Email);
        var reservation = await throttle.ReserveAsync(project.ProjectId, emailKey, cancellationToken).ConfigureAwait(false);
        if (reservation is Reservation.Locked locked)
        {
            Count(metrics, dryRun, "throttled");
            return SessionEndpoints.Throttled(locked.RetryAfter);
        }

        // Anything that is not an email is no user: no lookup, the same dummy hash and the same answer.
        var user = UserEmail.TryCreate(request.Email, out var email, out _)
            ? await FindAsync(database, project.ProjectId, email.Normalized, cancellationToken).ConfigureAwait(false)
            : null;

        if (reservation is Reservation.Counted { LockedNow: true })
        {
            LogLocked(logger, user?.Id.ToString() ?? "unknown", ip);
        }

        var stored = user?.PasswordHash;
        PasswordCheck check;
        try
        {
            if (stored is null)
            {
                await hashes.VerifyDummyAsync(request.Password, cancellationToken).ConfigureAwait(false);
                check = default;
            }
            else
            {
                check = await hashes.VerifyAsync(request.Password, stored, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (AuthBusyException)
        {
            Count(metrics, dryRun, "busy");
            return SessionEndpoints.Busy();
        }

        if (!check.Valid)
        {
            return Invalid(logger, metrics, dryRun, user?.Id, ip);
        }

        // An upgrade is hashed before the transaction, so no row lock waits on Argon2id; it is bookkeeping, so a full
        // hash limit only skips it (the next sign in does it).
        string? upgraded = null;
        if (check.NeedsUpgrade)
        {
            try
            {
                upgraded = await hashes.HashAsync(request.Password, cancellationToken).ConfigureAwait(false);
            }
            catch (AuthBusyException)
            {
                upgraded = null;
            }
        }

        PasswordFlow.ActAs(tenant, project, user!.Id);
        if (!await starter.EnsureSigningKeyAsync(project.ProjectId, project.OrganizationId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(project.ProjectId);
        }

        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(project.ProjectId);
        }

        var current = await UserSessionRows.ReadUserAsync(connection, transaction, user.Id, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (current is null || current.PasswordHash != stored)
        {
            // A reset or a change committed between the verify and the lock: the verified password is no longer the user's.
            return Invalid(logger, metrics, dryRun, user.Id, ip);
        }

        if (upgraded is not null)
        {
            // Spec 0010's named exception: a hash upgrade on sign in writes no event.
            await using var upgrade = new NpgsqlCommand(UpgradeHash, connection, transaction);
            upgrade.Parameters.Add(UserSessionRows.Uuid(user.Id.Value));
            upgrade.Parameters.Add(new NpgsqlParameter { Value = upgraded, NpgsqlDbType = NpgsqlDbType.Text });
            upgrade.Parameters.Add(new NpgsqlParameter { Value = stored!, NpgsqlDbType = NpgsqlDbType.Text });
            await upgrade.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        UserSessionStart started;
        try
        {
            started = await starter.StartInAsync(connection, transaction, project.OrganizationId, current, UserSession.PasswordMethod,
                tenant.ClientIp, PasswordFlow.UserAgent(context), now, cancellationToken).ConfigureAwait(false);
        }
        catch (ApiException exception) when (SessionStarter.IsBlocked(exception))
        {
            // Spec 0027, AC-7: the password was right, so the attempt is no failure: its count goes, nothing else changes.
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await throttle.ClearAsync(project.ProjectId, emailKey, cancellationToken).ConfigureAwait(false);
            Count(metrics, dryRun, "blocked");
            throw;
        }

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);

        // As spec 0010's sign in: a proven password clears the count, also in a dry run.
        await throttle.ClearAsync(project.ProjectId, emailKey, cancellationToken).ConfigureAwait(false);
        starter.Completed(started);
        Count(metrics, dryRun, "success");
        return ApiResults.Created("/v1/auth/session", starter.Body(started, current));
    }

    /// <summary>The project's user with this normalized email, read under the project's wall, or <see langword="null"/>.</summary>
    internal static async Task<User?> FindAsync(NpgsqlDataSource database, ProjectId projectId, string emailNormalized, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var user = await UserSessionRows.ReadUserByEmailAsync(connection, transaction, emailNormalized, forUpdate: false, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return user;
    }

    private static ProblemResult Invalid(ILogger logger, AuthMetrics metrics, IDryRunContext dryRun, UserId? userId, string ip)
    {
        if (userId is { } id)
        {
            LogFailed(logger, id, ip);
        }
        else
        {
            LogFailedUnknown(logger, ip);
        }

        Count(metrics, dryRun, "invalid");
        return AuthErrors.InvalidCredentials.Problem("The email or the password is wrong.",
            "Check the email and the password. A forgotten password is reset from an emailed link.");
    }

    private static void Count(AuthMetrics metrics, IDryRunContext dryRun, string outcome)
    {
        if (!dryRun.Active)
        {
            metrics.UserSignIn(outcome);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "A password sign in failed for the user {UserId} from {Ip}")]
    private static partial void LogFailed(ILogger logger, UserId userId, string ip);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Too many password sign ins failed for the user {User} from {Ip}: the email is locked for one window")]
    private static partial void LogLocked(ILogger logger, string user, string ip);

    [LoggerMessage(Level = LogLevel.Information, Message = "A password sign in failed for an unknown user from {Ip}")]
    private static partial void LogFailedUnknown(ILogger logger, string ip);
}
