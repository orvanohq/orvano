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
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Modules.Auth.Passwords;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.PasswordSignIn;

/// <summary>
/// <c>auth.sign_up_with_password</c> (spec 0018, "Sign up"): checks the email and the password, hashes it, then in one
/// transaction inserts the user, writes <c>user.created</c>, queues the verification email when a <c>redirect_url</c>
/// is given, and starts the session, so a new user never lacks the session the answer promises.
/// </summary>
internal static partial class SignUpEndpoint
{
    public static async Task<Results<Created<UserTokensBody>, ProblemResult>> HandleAsync(
        PasswordSignUpRequest request,
        HttpContext context,
        TenantContextHolder tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        PasswordPolicy policy,
        Security.AuthLimiter limiter,
        Security.SecuritySettingsCache security,
        SignInMethods.SignInGate methods,
        PasswordHashGate hashes,
        IAuthEmails emails,
        IOptions<AuthOptions> options,
        SessionStarter starter,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        [FromKeyedServices(RejectionLimiter.UserTokens)] RejectionLimiter credentials,
        AuthMetrics metrics,
        TimeProvider time,
        ILogger<PasswordEndpointsLog> logger,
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

        // The link first (it reads nothing), then the limits (spec 0026, AC-6), then the rules that need no outside call,
        // SMTP and the breach check (spec 0018, "Sign up").
        EmailToken? token = null;
        string? link = null;
        if (request.RedirectUrl is not null)
        {
            token = EmailToken.Generate();
            if (!RedirectLink.TryBuild(request.RedirectUrl, projects, project.ProjectId, token, EmailTokenKinds.ActionOf(EmailTokenKinds.Verification), out link, out var linkRefusal))
            {
                return EmailLinkFlow.LinkRefused(linkRefusal);
            }
        }

        // Spec 0027, AC-13 and AC-14: the switches, from the cache, before the limits count.
        if (await methods.CheckMethodAsync(project.ProjectId, SignInMethods.SignInMethodNames.Password, cancellationToken).ConfigureAwait(false) is { } off)
        {
            return off;
        }

        if (await methods.CheckSignUpAsync(project.ProjectId, SignInMethods.SignInMethodNames.Password, cancellationToken).ConfigureAwait(false) is { } closed)
        {
            return closed;
        }

        if (await limiter.CheckAsync(project.ProjectId, Security.AuthLimitNames.SignUpPerIp, Security.AuthLimitNames.SignUpPerEmail, tenant.ClientIp, email.Normalized,
                cancellationToken).ConfigureAwait(false) is { } limited)
        {
            return limited;
        }

        var rules = await security.GetAsync(project.ProjectId, cancellationToken).ConfigureAwait(false);
        if (PasswordRules.Evaluate(request.Password, email.Value, rules.PasswordMinLength) is { } weak)
        {
            return PasswordFlow.Refused("password", weak);
        }

        if (link is not null && !await emails.IsConfiguredAsync(project.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return EmailLinkFlow.NotConfigured();
        }

        if (await policy.CheckAsync(request.Password, email.Value, rules.PasswordMinLength, rules.BreachedPasswordCheck, cancellationToken).ConfigureAwait(false) is { } refusal)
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

        // The new user is the actor of user.created, user_session.created and any signing_key.created.
        var userId = UserId.New();
        PasswordFlow.ActAs(tenant, project, userId);
        if (!await starter.EnsureSigningKeyAsync(project.ProjectId, project.OrganizationId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(project.ProjectId);
        }

        var now = time.GetUtcNow();
        var user = User.Create(project.ProjectId, email, now, userId, hash);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(project.ProjectId);
        }

        try
        {
            await UserSessionRows.InsertUserAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation && exception.ConstraintName == Persistence.AuthDbContext.UserEmailIndex)
        {
            return EmailTaken();
        }

        await UserEndpoints.WriteCreatedAsync(outbox, audit, connection, transaction, project.OrganizationId, user, cancellationToken).ConfigureAwait(false);
        if (token is not null && link is not null)
        {
            // The email is queued in this transaction, so a refused sign up (a taken email) sends nothing.
            var expiresAt = now + options.Value.UserEmails.VerificationLifetime;
            await EmailTokenStore.ReplaceAsync(connection, transaction, project.ProjectId, user.Id, EmailTokenKinds.Verification, token, user.EmailNormalized!, now, expiresAt, cancellationToken).ConfigureAwait(false);
            var emailId = await emails.QueueAsync(connection, transaction,
                new AuthEmailRequest(project.ProjectId, AuthEmailKind.Verification, user.Email!, user.Id, link, null, expiresAt), cancellationToken).ConfigureAwait(false);
            await UserChanges.VerificationRequestedAsync(outbox, audit, connection, transaction, project.OrganizationId, user, emailId, expiresAt, now, cancellationToken).ConfigureAwait(false);
        }

        var started = await starter.StartInAsync(connection, transaction, project.OrganizationId, user, UserSession.PasswordMethod,
            tenant.ClientIp, PasswordFlow.UserAgent(context), now, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);

        starter.Completed(started);
        if (!dryRun.Active)
        {
            metrics.UserSignUp(verification: token is not null);
            if (token is not null)
            {
                credentials.RememberIssued(token.Hash);
                metrics.EmailTokenIssued(EmailTokenKinds.Verification);
            }

            LogSignedUp(logger, user.Id, project.ProjectId);
        }

        return ApiResults.Created("/v1/auth/session", starter.Body(started, user));
    }

    /// <summary>The <c>409</c> for an email a user of the project already has, with or without a password.</summary>
    internal static ProblemResult EmailTaken() =>
        AuthErrors.UserEmailTaken.Problem("A user of this project already has this email.",
            "Sign in instead. A user made by a server key has no password yet; it gets one through a password reset.");

    [LoggerMessage(Level = LogLevel.Information, Message = "The user {UserId} signed up with a password in the project {ProjectId}")]
    private static partial void LogSignedUp(ILogger logger, UserId userId, ProjectId projectId);
}
