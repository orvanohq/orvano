using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.Passwords;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.PasswordSignIn;

/// <summary>
/// The email and password operations (spec 0018, "API surface"), tagged <c>client</c> and acting in the project in
/// <c>Orvano-Project</c>: sign up and sign in, anonymous, each ending in a session; change, for the signed in user.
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
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.UserEmailTaken, AuthErrors.Busy);

        auth.MapPost("/password/sign_in", SignInEndpoint.HandleAsync)
            .AllowAnonymous()
            .RequiresProject()
            .WithSecretResponse()
            .WithName("auth.sign_in_with_password")
            .WithSummary("Sign in with an email and a password. A wrong password, an unknown email and a user with no password give the same answer.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.InvalidCredentials, AuthErrors.SignInThrottled, AuthErrors.Busy);

        auth.MapPost("/password/change", ChangePasswordEndpoint.HandleAsync)
            .RequiresNoScope()
            .RequiresProject()
            .WithName("auth.change_password")
            .WithSummary("Change the signed in user's password. Every other session of the user ends; this one keeps working.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.UserCurrentPasswordWrong, AuthErrors.PasswordNotSet,
                AuthErrors.SignInThrottled, AuthErrors.Busy);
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
