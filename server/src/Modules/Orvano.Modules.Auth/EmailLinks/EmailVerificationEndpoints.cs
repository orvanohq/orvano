using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.PasswordSignIn;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Modules.Auth.UserSessions.Identify;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.EmailLinks;

/// <summary>
/// <c>auth.send_email_verification</c> and <c>auth.verify_email</c> (spec 0018, "Send verification" and "Verify"):
/// a signed in user asks for a link that proves their email, at most once a minute; anyone holding a current link
/// proves it. Every token that does not work gets one answer and counts in the <c>"user_tokens"</c> limiter.
/// </summary>
internal static partial class EmailVerificationEndpoints
{
    /// <summary>The least time between two verification emails to one user.</summary>
    public static readonly TimeSpan ResendAfter = TimeSpan.FromSeconds(60);

    public static async Task<Results<Accepted, ProblemResult>> SendAsync(
        SendEmailVerificationRequest request,
        HttpContext context,
        TenantContextHolder tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        IAuthEmails emails,
        Passwordless.SignInEmailGate gate,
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
        if (context.Features.Get<UserCaller>() is not { } caller)
        {
            return PlatformErrors.AuthForbidden.Problem("Only a signed in user may ask for a verification email.");
        }

        var (projectId, organizationId) = UserEndpoints.Tenant(tenant);
        var token = EmailToken.Generate();
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(projectId);
        }

        var user = await UserSessionRows.ReadUserAsync(connection, transaction, caller.UserId, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return CredentialErrors.SessionEnded.Problem("This access token's session has ended. Sign in again.");
        }

        if (user.EmailVerifiedAt is not null)
        {
            return AuthErrors.EmailAlreadyVerified.Problem("The user's email is already verified.");
        }

        if (user.Email is not { } address || user.EmailNormalized is not { } normalized)
        {
            return AuthErrors.UserEmailMissing.Problem("The user has no email to verify.");
        }

        if (!RedirectLink.TryBuild(request.RedirectUrl, projects, projectId, token, EmailTokenKinds.ActionOf(EmailTokenKinds.Verification), out var link, out var refusal))
        {
            return EmailLinkFlow.LinkRefused(refusal);
        }

        // Spec 0026, AC-7: the send limits, keyed by the stored email, before SMTP and any write.
        if (await gate.CheckAsync(projectId, normalized, EmailTokenKinds.Verification, tenant.ClientIp, cancellationToken).ConfigureAwait(false) is { } limited)
        {
            return limited;
        }

        if (!await emails.IsConfiguredAsync(projectId, cancellationToken).ConfigureAwait(false))
        {
            return EmailLinkFlow.NotConfigured();
        }

        // One email a minute: a newer request inside that minute changes nothing and says when to ask again.
        if (await EmailTokenStore.CreatedAtAsync(connection, transaction, user.Id, EmailTokenKinds.Verification, cancellationToken).ConfigureAwait(false) is { } created
            && now - created < ResendAfter)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            context.Response.Headers.RetryAfter = EmailLinkFlow.Seconds(created + ResendAfter - now);
            return TypedResults.Accepted((string?)null);
        }

        var expiresAt = now + options.Value.UserEmails.VerificationLifetime;
        await EmailTokenStore.ReplaceAsync(connection, transaction, projectId, user.Id, EmailTokenKinds.Verification, token, normalized, now, expiresAt, cancellationToken).ConfigureAwait(false);
        var emailId = await emails.QueueAsync(connection, transaction,
            new AuthEmailRequest(projectId, AuthEmailKind.Verification, address, user.Id, link, null, expiresAt), cancellationToken).ConfigureAwait(false);
        await UserChanges.VerificationRequestedAsync(outbox, audit, connection, transaction, organizationId, user, emailId, expiresAt, now, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            limiter.RememberIssued(token.Hash);
            metrics.EmailTokenIssued(EmailTokenKinds.Verification);
        }

        return TypedResults.Accepted((string?)null);
    }

    public static async Task<Results<Ok<UserBody>, ProblemResult>> VerifyAsync(
        VerifyEmailRequest request,
        HttpContext context,
        TenantContextHolder tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        [FromKeyedServices(RejectionLimiter.UserTokens)] RejectionLimiter limiter,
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

        // A wrong form costs no read, and the limiter neither checks nor counts it.
        if (!EmailToken.TryParse(request.Token, out var token))
        {
            return Invalid(metrics, dryRun, EmailTokenKinds.Verification);
        }

        var ip = tenant.ClientIp;
        if (!limiter.Allows(ip, token.Hash))
        {
            return EmailLinkFlow.Limited(limiter);
        }

        var found = await FindAsync(database, project.ProjectId, token, EmailTokenKinds.Verification, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            limiter.Rejected(ip, token.Hash);
            return Invalid(metrics, dryRun, EmailTokenKinds.Verification);
        }

        PasswordFlow.ActAs(tenant, project, found.UserId);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(project.ProjectId);
        }

        // Lock order: the user, then the token; then check again, since a reset or a newer link may have won.
        var user = await UserSessionRows.ReadUserAsync(connection, transaction, found.UserId, forUpdate: true, cancellationToken).ConfigureAwait(false);
        var row = user is null ? null : await EmailTokenStore.FindAsync(connection, transaction, token, EmailTokenKinds.Verification, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (user is null || row is null || row.UserId != user.Id || !row.IsCurrentFor(user.EmailNormalized, now) || user.EmailVerifiedAt is not null)
        {
            limiter.Rejected(ip, token.Hash);
            return Invalid(metrics, dryRun, EmailTokenKinds.Verification);
        }

        user.MarkEmailVerified(now);
        await UserSessionRows.UpdateCredentialsAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
        await EmailTokenStore.DeleteAsync(connection, transaction, user.Id, EmailTokenKinds.Verification, cancellationToken).ConfigureAwait(false);
        await UserChanges.EmailVerifiedAsync(outbox, audit, connection, transaction, project.OrganizationId, user, UserChanges.ViaLink, now, cancellationToken).ConfigureAwait(false);
        await OAuth.UserIdentityStore.LoadAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            metrics.EmailTokenUsed(EmailTokenKinds.Verification, "used");
            LogVerified(logger, user.Id);
        }

        return TypedResults.Ok(UserBody.From(user));
    }

    /// <summary>The token row of this kind, read under the project's wall with no lock, to learn its user.</summary>
    internal static async Task<EmailTokenRow?> FindAsync(NpgsqlDataSource database, ProjectId projectId, EmailToken token, string kind, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var row = await EmailTokenStore.FindAsync(connection, transaction, token, kind, forUpdate: false, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return row;
    }

    /// <summary>The one answer for a token that does not work, counted in the metric outside dry runs.</summary>
    internal static ProblemResult Invalid(AuthMetrics metrics, IDryRunContext dryRun, string kind)
    {
        if (!dryRun.Active)
        {
            metrics.EmailTokenUsed(kind, "invalid");
        }

        return EmailLinkFlow.InvalidToken();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The user {UserId} verified their email")]
    private static partial void LogVerified(ILogger logger, UserId userId);
}
