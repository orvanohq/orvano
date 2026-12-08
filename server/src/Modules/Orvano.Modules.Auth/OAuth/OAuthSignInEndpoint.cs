using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.PasswordSignIn;
using Orvano.Modules.Auth.UserSessions;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>
/// <c>auth.sign_in_with_oauth</c> (spec 0022, AC-7 to AC-11): swaps the one time code from a Google or Apple sign in
/// and its PKCE verifier for a session. Tagged <c>client</c>, anonymous, acting in the project in <c>Orvano-Project</c>.
/// </summary>
internal static class OAuthSignInEndpoint
{
    public static void Map(RouteGroupBuilder auth)
    {
        auth.MapPost("/oauth/sign_in", SignInAsync)
            .AllowAnonymous()
            .RequiresProject()
            .WithSecretResponse()
            .WithName("auth.sign_in_with_oauth")
            .WithSummary("Finish a Google or Apple sign in: swap the orvano_token your page received and the PKCE verifier for a session. The code works once; the user is found by the provider account, else by a verified email, else created unless the start said create_user false.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.OAuthCodeInvalid, AuthErrors.OAuthEmailUnverified,
                AuthErrors.OAuthNoAccount, AuthErrors.IdentityConflict, AuthErrors.OAuthProviderDisabled, AuthErrors.RateLimited, CredentialErrors.TokenLookupsLimited, AuthErrors.Busy,
                AuthErrors.UserBlocked, AuthErrors.SignUpDisabled);
    }

    private static async Task<Results<Created<UserTokensBody>, ProblemResult>> SignInAsync(
        OAuthSignInRequest request,
        HttpContext context,
        TenantContextHolder tenant,
        [FromKeyedServices(RejectionLimiter.UserTokens)] RejectionLimiter limiter,
        OAuthSignIn signIn,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (PasswordFlow.Anonymous(context, tenant) is not { } project)
        {
            return PasswordFlow.NoCredentials();
        }

        return await signIn.SignInAsync(context, project, request, limiter, cancellationToken).ConfigureAwait(false);
    }
}
