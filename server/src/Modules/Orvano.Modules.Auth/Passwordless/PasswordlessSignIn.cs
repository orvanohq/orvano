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
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Modules.Auth.PasswordSignIn;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Passwordless;

/// <summary>
/// The use step both passwordless sign ins end in (spec 0021, "Use step"): in one transaction it finds or creates the
/// user of the token's email, proves the email, clears a password set before the email was proven (AC-9), deletes every
/// sign in token of the email and starts the session. The caller already found the token (by hash, or by email and a
/// code that matched) and passes it here; this step checks it again under the locks.
/// </summary>
internal sealed partial class PasswordlessSignIn(
    TenantContextHolder tenant,
    NpgsqlDataSource database,
    IProjectDirectory projects,
    SessionStarter starter,
    UserSignInThrottle throttle,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    IDryRunContext dryRun,
    AuthMetrics metrics,
    TimeProvider time,
    ILogger<PasswordlessSignIn> logger)
{
    /// <summary>Signs in with <paramref name="token"/>. A refusal counts in <paramref name="limiter"/>.</summary>
    public async Task<Results<Created<UserTokensBody>, ProblemResult>> UseAsync(HttpContext context, AnonymousProject project, SignInToken token,
        RejectionLimiter limiter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(limiter);

        // The actor is set once per request, so it is chosen first: the user who has the email now, or the ID a new
        // user will get. Then the signing key, in a transaction of its own (spec 0018, "Signing key first").
        var existing = await ReadUserIdAsync(project.ProjectId, token.EmailNormalized, cancellationToken).ConfigureAwait(false);
        var actorId = existing ?? UserId.New();
        PasswordFlow.ActAs(tenant, project, actorId);
        if (!await starter.EnsureSigningKeyAsync(project.ProjectId, project.OrganizationId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(project.ProjectId);
        }

        var now = time.GetUtcNow();
        var method = token.Kind;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(project.ProjectId);
        }

        // Lock order: the user, then both of the email's sign in tokens; then check again, since another sign in may have won.
        var user = await UserSessionRows.ReadUserByEmailAsync(connection, transaction, token.EmailNormalized, forUpdate: true, cancellationToken).ConfigureAwait(false);
        var rows = await SignInTokenStore.LockEmailAsync(connection, transaction, project.ProjectId, token.EmailNormalized, cancellationToken).ConfigureAwait(false);
        var row = rows.Find(r => r.Kind == token.Kind);
        if (row is null || !Passcode.Matches(row.TokenHash, token.TokenHash) || !row.IsUsable(now))
        {
            return Refuse(limiter, method);
        }

        if (user?.Id != existing)
        {
            // A user with the email appeared (a parallel sign up) or went since the first read. The token is kept and
            // nothing is counted: the same request again finds that user and signs it in (spec 0021, AC-4).
            return Raced();
        }

        var created = false;
        var cleared = false;
        var ended = new List<UserSessionId>();
        if (user is null)
        {
            if (!row.CreateUser || !UserEmail.TryCreate(row.Email, out var email, out _) || email.Normalized != row.EmailNormalized)
            {
                return Refuse(limiter, method);
            }

            // The new user, already the actor, names user.created, user.email_verified and user_session.created.
            user = User.Create(project.ProjectId, email, now, actorId);
            user.MarkEmailVerified(now);
            try
            {
                await UserSessionRows.InsertUserAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation
                && exception.ConstraintName == Persistence.AuthDbContext.UserEmailIndex)
            {
                return Raced();
            }

            await UserEndpoints.WriteCreatedAsync(outbox, audit, connection, transaction, project.OrganizationId, user, cancellationToken).ConfigureAwait(false);
            await UserChanges.EmailVerifiedAsync(outbox, audit, connection, transaction, project.OrganizationId, user, method, now, cancellationToken).ConfigureAwait(false);
            created = true;
        }
        else if (user.EmailVerifiedAt is null)
        {
            cleared = await ProveEmailAsync(connection, transaction, project, user, method, ended, now, cancellationToken).ConfigureAwait(false);
        }

        await SignInTokenStore.DeleteEmailAsync(connection, transaction, project.ProjectId, token.EmailNormalized, cancellationToken).ConfigureAwait(false);
        var started = await starter.StartInAsync(connection, transaction, project.OrganizationId, user, method,
            tenant.ClientIp, PasswordFlow.UserAgent(context), now, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);

        if (!dryRun.Active)
        {
            // A passwordless sign in proves the inbox, so it lifts any password lock on the email, as a reset does.
            await throttle.ClearAsync(project.ProjectId, UserSignInThrottle.KeyFor(user.EmailNormalized), cancellationToken).ConfigureAwait(false);
            metrics.EmailTokenUsed(method, "used");
            if (created)
            {
                metrics.PasswordlessUserCreated(method);
                LogUserCreated(logger, user.Id, method, project.ProjectId);
            }

            if (cleared)
            {
                metrics.UnprovenPasswordCleared();
                metrics.UserPasswordChanged(UserChanges.ReasonCleared);
                metrics.UserSessionsEnded(EndReasons.PasswordCleared, ended.Count);
                foreach (var sessionId in ended)
                {
                    SessionStarter.LogEnded(logger, sessionId, user.Id, EndReasons.PasswordCleared);
                }

                LogPasswordCleared(logger, user.Id, ended.Count);
            }
        }

        starter.Completed(started);
        return ApiResults.Created("/v1/auth/session", starter.Body(started, user));
    }

    // An existing user whose email was not proven yet: prove it, and when a password was set before (AC-9) clear it,
    // with every email token and every session of the user. Answers whether a password was cleared.
    private async Task<bool> ProveEmailAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AnonymousProject project, User user, string method,
        List<UserSessionId> ended, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var unproven = user.HasUnprovenPassword;
        user.MarkEmailVerified(now);
        if (unproven)
        {
            user.ClearPassword(now);
        }

        await UserSessionRows.UpdateCredentialsAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
        await EmailTokenStore.DeleteAsync(connection, transaction, user.Id, unproven ? null : EmailTokenKinds.Verification, cancellationToken).ConfigureAwait(false);
        await UserChanges.EmailVerifiedAsync(outbox, audit, connection, transaction, project.OrganizationId, user, method, now, cancellationToken).ConfigureAwait(false);
        if (!unproven)
        {
            return false;
        }

        ended.AddRange(await UserSessionRows.DeleteAllAsync(connection, transaction, user.Id, cancellationToken).ConfigureAwait(false));
        foreach (var sessionId in ended)
        {
            await UserSessionRows.WriteEndedAsync(outbox, audit, connection, transaction, project.OrganizationId, project.ProjectId, sessionId, user.Id,
                EndReasons.PasswordCleared, now, cancellationToken).ConfigureAwait(false);
        }

        await UserChanges.PasswordChangedAsync(outbox, audit, connection, transaction, project.OrganizationId, user, UserChanges.ReasonCleared, ended.Count, now, cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    // The user's ID by email, read with no lock in a short transaction of its own, or null.
    private async Task<UserId?> ReadUserIdAsync(ProjectId projectId, string emailNormalized, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var user = await UserSessionRows.ReadUserByEmailAsync(connection, transaction, emailNormalized, forUpdate: false, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return user?.Id;
    }

    // The 503 for a sign in that lost a race with a change to the email's user: try again.
    private static ProblemResult Raced() =>
        AuthErrors.Busy.Problem("Another change to this email's user finished first. Send the same request again.").WithHeader("Retry-After", "1");

    // A token that no longer works under the locks: one answer per kind, counted in the address limiter.
    private ProblemResult Refuse(RejectionLimiter limiter, string kind)
    {
        limiter.Rejected(tenant.ClientIp);
        return PasswordlessFlow.Invalid(metrics, dryRun, kind);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the user {UserId} at their first {Method} sign in in the project {ProjectId}")]
    private static partial void LogUserCreated(ILogger logger, UserId userId, string method, ProjectId projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cleared the password the user {UserId} had before proving their email; {Ended} sessions ended")]
    private static partial void LogPasswordCleared(ILogger logger, UserId userId, int ended);
}

/// <summary>The answers the passwordless flows share (spec 0021).</summary>
internal static class PasswordlessFlow
{
    /// <summary>The one refusal of a kind, whatever the reason: <c>auth.email_token_invalid</c> for a link, <c>auth.passcode_invalid</c> for a code.</summary>
    public static ProblemResult Invalid(AuthMetrics metrics, IDryRunContext dryRun, string kind)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(dryRun);
        if (!dryRun.Active)
        {
            metrics.EmailTokenUsed(kind, "invalid");
        }

        return kind == SignInTokenKinds.MagicLink
            ? EmailLinkFlow.InvalidToken()
            : AuthErrors.PasscodeInvalid.Problem("The code is not valid.");
    }
}
