using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Modules.Auth.Passwords;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.PasswordSignIn;

/// <summary>
/// <c>auth.send_password_reset</c> and <c>auth.reset_password</c> (spec 0018, "Recovery" and "Reset"): anyone may ask
/// for a reset email and gets the same <c>202</c> whether or not a user has the email; the link's holder sets a new
/// password, which ends every session of the user, proves the email and starts a new session.
/// </summary>
internal static partial class PasswordResetEndpoints
{
    /// <summary>The least time between two reset emails to one user, so a stranger cannot keep voiding a pending link.</summary>
    public static readonly TimeSpan ResendAfter = TimeSpan.FromMinutes(5);

    public static async Task<Results<Accepted, ProblemResult>> RecoverAsync(
        PasswordRecoveryRequest request,
        HttpContext context,
        TenantContextHolder tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        IAuthEmails emails,
        Passwordless.SignInEmailGate gate,
        SignInMethods.SignInGate methods,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        [FromKeyedServices(RejectionLimiter.UserTokens)] RejectionLimiter limiter,
        IOptions<AuthOptions> options,
        AuthMetrics metrics,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (PasswordFlow.Anonymous(context, tenant) is not { } project)
        {
            return PasswordFlow.NoCredentials();
        }

        if (!UserEmail.TryCreate(request.Email, out var email, out var emailReason))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "email", "invalid_format", emailReason));
        }

        var token = EmailToken.Generate();
        if (!RedirectLink.TryBuild(request.RedirectUrl, projects, project.ProjectId, token, EmailTokenKinds.ActionOf(EmailTokenKinds.PasswordReset), out var link, out var refusal))
        {
            return EmailLinkFlow.LinkRefused(refusal);
        }

        // Spec 0027, AC-13: the switch, from the cache, before the limits count.
        if (await methods.CheckMethodAsync(project.ProjectId, SignInMethods.SignInMethodNames.Password, cancellationToken).ConfigureAwait(false) is { } off)
        {
            return off;
        }

        // Spec 0026, AC-7: the send limits, before SMTP and any read.
        if (await gate.CheckAsync(project.ProjectId, email.Normalized, EmailTokenKinds.PasswordReset, tenant.ClientIp, cancellationToken).ConfigureAwait(false) is { } limited)
        {
            return limited;
        }

        if (!await emails.IsConfiguredAsync(project.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return EmailLinkFlow.NotConfigured();
        }

        // Whoever asked is unknown: the event row's actor is system, its audit row's anonymous.
        tenant.Set(Actor.System, project.OrganizationId, project.ProjectId);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(project.ProjectId);
        }

        var user = await UserSessionRows.ReadUserByEmailAsync(connection, transaction, email.Normalized, forUpdate: true, cancellationToken).ConfigureAwait(false);
        var recent = user is not null
            && await EmailTokenStore.CreatedAtAsync(connection, transaction, user.Id, EmailTokenKinds.PasswordReset, cancellationToken).ConfigureAwait(false) is { } created
            && now - created < ResendAfter;
        if (user is null || recent || user.Blocked)
        {
            // The same answer for an unknown email, a request inside 5 minutes and a blocked user (spec 0027 AC-7),
            // with nothing written.
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return TypedResults.Accepted((string?)null);
        }

        var expiresAt = now + options.Value.UserEmails.PasswordResetLifetime;
        await EmailTokenStore.ReplaceAsync(connection, transaction, project.ProjectId, user.Id, EmailTokenKinds.PasswordReset, token, user.EmailNormalized!, now, expiresAt, cancellationToken).ConfigureAwait(false);
        var emailId = await emails.QueueAsync(connection, transaction,
            new AuthEmailRequest(project.ProjectId, AuthEmailKind.PasswordReset, user.Email!, user.Id, link, null, expiresAt), cancellationToken).ConfigureAwait(false);
        await UserChanges.PasswordResetRequestedAsync(outbox, audit, connection, transaction, project.OrganizationId, user, emailId, expiresAt, now, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            limiter.RememberIssued(token.Hash);
            metrics.EmailTokenIssued(EmailTokenKinds.PasswordReset);
        }

        return TypedResults.Accepted((string?)null);
    }

    public static async Task<Results<Created<UserTokensBody>, ProblemResult>> ResetAsync(
        PasswordResetRequest request,
        HttpContext context,
        TenantContextHolder tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        PasswordPolicy policy,
        PasswordHashGate hashes,
        UserSignInThrottle throttle,
        [FromKeyedServices(RejectionLimiter.UserTokens)] RejectionLimiter limiter,
        Security.AuthLimiter authLimits,
        Security.SecuritySettingsCache security,
        SignInMethods.SignInGate methods,
        SessionStarter starter,
        IOutboxWriter outbox,
        IAuditWriter audit,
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

        const string Kind = EmailTokenKinds.PasswordReset;
        if (!EmailToken.TryParse(request.Token, out var token))
        {
            return EmailVerificationEndpoints.Invalid(metrics, dryRun, Kind);
        }

        if (await methods.CheckMethodAsync(project.ProjectId, SignInMethods.SignInMethodNames.Password, cancellationToken).ConfigureAwait(false) is { } off)
        {
            return off;
        }

        var ip = tenant.ClientIp;
        if (await authLimits.CheckAsync(project.ProjectId, Security.AuthLimitNames.SignInPerIp, null, ip, null, cancellationToken).ConfigureAwait(false) is { } limited)
        {
            return limited;
        }

        if (!limiter.Allows(ip, token.Hash))
        {
            return EmailLinkFlow.Limited(limiter);
        }

        var (found, owner) = await FindAsync(database, project.ProjectId, token, cancellationToken).ConfigureAwait(false);
        if (found is null || owner is null)
        {
            limiter.Rejected(ip, token.Hash);
            return EmailVerificationEndpoints.Invalid(metrics, dryRun, Kind);
        }

        // A refused password leaves the token usable and counts nothing.
        var rules = await security.GetAsync(project.ProjectId, cancellationToken).ConfigureAwait(false);
        if (await policy.CheckAsync(request.Password, owner.Email, rules.PasswordMinLength, rules.BreachedPasswordCheck, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return PasswordFlow.Refused("password", refusal);
        }

        string hash;
        try
        {
            hash = await hashes.HashAsync(request.Password, cancellationToken).ConfigureAwait(false);
        }
        catch (AuthBusyException)
        {
            return SessionEndpoints.Busy();
        }

        PasswordFlow.ActAs(tenant, project, owner.Id);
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

        // Lock order: the user, then the token; then check again, since another reset or a newer link may have won.
        var user = await UserSessionRows.ReadUserAsync(connection, transaction, owner.Id, forUpdate: true, cancellationToken).ConfigureAwait(false);
        var row = user is null ? null : await EmailTokenStore.FindAsync(connection, transaction, token, Kind, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (user is null || row is null || row.UserId != user.Id || !row.IsCurrentFor(user.EmailNormalized, now))
        {
            limiter.Rejected(ip, token.Hash);
            return EmailVerificationEndpoints.Invalid(metrics, dryRun, Kind);
        }

        var verifiedNow = user.EmailVerifiedAt is null;
        user.SetPassword(hash, now);
        user.MarkEmailVerified(now);
        await UserSessionRows.UpdateCredentialsAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
        if (verifiedNow)
        {
            await UserChanges.EmailVerifiedAsync(outbox, audit, connection, transaction, project.OrganizationId, user, UserChanges.ViaPasswordReset, now, cancellationToken).ConfigureAwait(false);
        }

        await EmailTokenStore.DeleteAsync(connection, transaction, user.Id, null, cancellationToken).ConfigureAwait(false);
        var ended = await UserSessionRows.DeleteAllAsync(connection, transaction, user.Id, cancellationToken).ConfigureAwait(false);
        foreach (var sessionId in ended)
        {
            await UserSessionRows.WriteEndedAsync(outbox, audit, connection, transaction, project.OrganizationId, project.ProjectId, sessionId, user.Id,
                EndReasons.PasswordReset, now, cancellationToken).ConfigureAwait(false);
        }

        await UserChanges.PasswordChangedAsync(outbox, audit, connection, transaction, project.OrganizationId, user, UserChanges.ReasonReset, ended.Count, now, cancellationToken).ConfigureAwait(false);
        var started = await starter.StartInAsync(connection, transaction, project.OrganizationId, user, UserSession.PasswordMethod,
            tenant.ClientIp, PasswordFlow.UserAgent(context), now, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);

        // A completed reset lifts any lock on the email (spec 0018, AC-7), like a success does.
        if (!dryRun.Active)
        {
            await throttle.ClearAsync(project.ProjectId, UserSignInThrottle.KeyFor(user.EmailNormalized), cancellationToken).ConfigureAwait(false);
            metrics.EmailTokenUsed(Kind, "used");
            metrics.UserPasswordChanged(UserChanges.ReasonReset);
            metrics.UserSessionsEnded(EndReasons.PasswordReset, ended.Count);
            foreach (var sessionId in ended)
            {
                SessionStarter.LogEnded(logger, sessionId, user.Id, EndReasons.PasswordReset);
            }

            LogReset(logger, user.Id, ended.Count);
        }

        starter.Completed(started);
        return ApiResults.Created("/v1/auth/session", starter.Body(started, user));
    }

    // The reset token row and its user, read under the project's wall with no lock.
    private static async Task<(EmailTokenRow? Row, User? Owner)> FindAsync(NpgsqlDataSource database, ProjectId projectId, EmailToken token, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var row = await EmailTokenStore.FindAsync(connection, transaction, token, EmailTokenKinds.PasswordReset, forUpdate: false, cancellationToken).ConfigureAwait(false);
        var owner = row is null ? null : await UserSessionRows.ReadUserAsync(connection, transaction, row.UserId, forUpdate: false, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (row, owner);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The user {UserId} reset their password; {Ended} sessions ended")]
    private static partial void LogReset(ILogger logger, UserId userId, int ended);
}
