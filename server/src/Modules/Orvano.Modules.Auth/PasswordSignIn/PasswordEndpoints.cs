using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Modules.Auth.Passwords;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.PasswordSignIn;

/// <summary>
/// The email and password operations (spec 0018, "API surface"), tagged <c>client</c> and acting in the project in
/// <c>Orvano-Project</c>: sign up, sign in and reset, anonymous, each ending in a session; the reset email and the
/// email verification link, anonymous; change and a new verification email, for the signed in user.
/// </summary>
internal static class PasswordEndpoints
{
    public static void Map(RouteGroupBuilder auth)
    {
        auth.MapPost("/password/sign_up", SignUpEndpoint.HandleAsync)
            .AllowAnonymous()
            .RequiresProject()
            .WithSecretResponse()
            .WithName("auth.sign_up_with_password")
            .WithSummary("Sign up with an email and a password. The user is signed in at once: the answer holds their access token and refresh token, and the user's email_verified says whether they proved the email yet.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.UserEmailTaken, AuthErrors.EmailNotConfigured, AuthErrors.RateLimited, AuthErrors.Busy,
                AuthErrors.MethodDisabled, AuthErrors.SignUpDisabled);

        auth.MapPost("/password/sign_in", SignInEndpoint.HandleAsync)
            .AllowAnonymous()
            .RequiresProject()
            .WithSecretResponse()
            .WithName("auth.sign_in_with_password")
            .WithSummary("Sign in with an email and a password. A wrong password, an unknown email and a user with no password give the same answer.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.InvalidCredentials, AuthErrors.SignInThrottled, AuthErrors.RateLimited, AuthErrors.Busy,
                AuthErrors.UserBlocked, AuthErrors.MethodDisabled);

        auth.MapPost("/password/change", ChangePasswordEndpoint.HandleAsync)
            .RequiresNoScope()
            .RequiresProject()
            .WithName("auth.change_password")
            .WithSummary("Change the signed in user's password. Every other session of the user ends; this one keeps working.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.UserCurrentPasswordWrong, AuthErrors.PasswordNotSet,
                AuthErrors.SignInThrottled, AuthErrors.RateLimited, AuthErrors.Busy);

        auth.MapPost("/password/recovery", PasswordResetEndpoints.RecoverAsync)
            .AllowAnonymous()
            .RequiresProject()
            .WithName("auth.send_password_reset")
            .WithSummary("Email a password reset link to the user with this email. The answer is the same whether or not a user has the email, and one user gets at most one reset email every 5 minutes.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.EmailNotConfigured, AuthErrors.RateLimited, AuthErrors.MethodDisabled);

        auth.MapPost("/password/reset", PasswordResetEndpoints.ResetAsync)
            .AllowAnonymous()
            .RequiresProject()
            .WithSecretResponse()
            .WithName("auth.reset_password")
            .WithSummary("Set a new password with the token from a reset link. Every session of the user ends, the email counts as verified, and the user is signed in on a new session.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.EmailTokenInvalid, AuthErrors.RateLimited, CredentialErrors.TokenLookupsLimited, AuthErrors.Busy,
                AuthErrors.UserBlocked, AuthErrors.MethodDisabled);

        auth.MapPost("/email/verification", EmailVerificationEndpoints.SendAsync)
            .RequiresNoScope()
            .RequiresProject()
            .WithName("auth.send_email_verification")
            .WithSummary("Email the signed in user a link that verifies their email. A newer link replaces the older one; within a minute of the last one nothing is sent and Retry-After says when to ask again.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.EmailAlreadyVerified, AuthErrors.UserEmailMissing, AuthErrors.EmailNotConfigured, AuthErrors.RateLimited);

        auth.MapPost("/email/verify", EmailVerificationEndpoints.VerifyAsync)
            .AllowAnonymous()
            .RequiresProject()
            .WithName("auth.verify_email")
            .WithSummary("Verify a user's email with the token from a verification link. It answers the user and starts no session.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.EmailTokenInvalid, CredentialErrors.TokenLookupsLimited);
    }
}

/// <summary>What the password flows share: the anonymous project, the actor, and the password field errors.</summary>
internal static class PasswordFlow
{
    /// <summary>
    /// The project an anonymous call acts in, resolved from <c>Orvano-Project</c> by the project stage, or
    /// <see langword="null"/> when the request also carried a credential (the pipeline set a caller), as refresh does.
    /// </summary>
    public static AnonymousProject? Anonymous(HttpContext context, TenantContextHolder tenant)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tenant);
        return tenant.IsSet ? null : context.Features.Get<AnonymousProject>();
    }

    /// <summary>The answer to an anonymous operation called with a credential.</summary>
    public static ProblemResult NoCredentials() =>
        PlatformErrors.AuthForbidden.Problem("This operation takes no credential: send it without an Authorization header or a session cookie.");

    /// <summary>Names the user as the actor of every event the request writes from here on.</summary>
    public static void ActAs(TenantContextHolder tenant, AnonymousProject project, UserId userId)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(project);
        tenant.Set(new Actor(ActorType.User, userId.Value, null), project.OrganizationId, project.ProjectId);
    }

    /// <summary>The <c>400</c> for a refused new password.</summary>
    public static ProblemResult Refused(string field, PasswordRefusal refusal)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        return PlatformErrors.ValidationFailed.Problem(new FieldError("body", field, refusal.Code, refusal.Reason));
    }

    /// <summary>The <c>User-Agent</c> header, or <see langword="null"/>; the session cuts it to 512 characters.</summary>
    public static string? UserAgent(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var value = context.Request.Headers.UserAgent.ToString();
        return value.Length == 0 ? null : value;
    }
}

/// <summary>The log category of the email and password operations.</summary>
internal sealed class PasswordEndpointsLog;
