using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.UserSessions.Identify;

/// <summary>"This request runs as this end user, in this session", set on <c>HttpContext.Features</c> by the user token stage.</summary>
/// <param name="SessionId">The session, the token's <c>sid</c>.</param>
/// <param name="UserId">The user, the token's <c>sub</c>.</param>
internal sealed record UserCaller(UserSessionId SessionId, UserId UserId);

/// <summary>
/// The request's <see cref="IEndUserClaims"/> (spec 0027, AC-11), scoped to the request: set once by the user token
/// stage, <see langword="null"/> for every other caller.
/// </summary>
internal sealed class EndUserClaimsHolder : IEndUserClaims
{
    /// <inheritdoc />
    public EndUserClaims? Current { get; private set; }

    public void Set(EndUserClaims claims)
    {
        ArgumentNullException.ThrowIfNull(claims);
        if (Current is not null)
        {
            throw new InvalidOperationException("The end user claims are set once per request.");
        }

        Current = claims;
    }
}

/// <summary>
/// Stage 6, order 120, between the cookie stage and the key stage (spec 0016, "User token identify"): turns
/// <c>Authorization: Bearer &lt;access token&gt;</c> into a user caller of the token's project. It answers nothing
/// itself; a refused token leaves a <see cref="RejectedCredential"/> that <c>Authorize</c> answers after the rate limit
/// counted the request. A caller already set, an anonymous endpoint, and an <c>ork_</c>, <c>ora_</c> or <c>orl_</c> token pass
/// untouched. The checks themselves are <see cref="AccessTokenCheck"/>, which the realtime socket shares (spec 0042).
/// </summary>
internal sealed class UserTokenIdentifyStage(RequestDelegate next, AccessTokenCheck check)
{
    private const string Bearer = "Bearer ";

    public async Task InvokeAsync(HttpContext context, TenantContextHolder tenant, EndUserClaimsHolder endUser)
    {
        if (ApiPaths.MatchedV1Endpoint(context) is not { } endpoint
            || tenant.IsSet
            || ReadToken(context.Request) is not { } token
            || endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var outcome = await check.CheckAsync(token, tenant.ClientIp, context.RequestAborted).ConfigureAwait(false);
        if (outcome.Token is not { } checkedToken)
        {
            context.Features.Set(new RejectedCredential(outcome.Error!, outcome.Detail!, outcome.Headers));
            await next(context).ConfigureAwait(false);
            return;
        }

        var claims = checkedToken.Claims;

        // Spec 0016: a user actor carries no name, so the append only audit log never holds an end user's email.
        tenant.Set(new Actor(ActorType.User, claims.UserId.Value, null), checkedToken.Project.OrganizationId, claims.ProjectId);
        context.Features.Set(new UserCaller(claims.SessionId, claims.UserId));
        // Spec 0027: the labels come from the user row read with the session, never from the token's own claim.
        endUser.Set(new EndUserClaims(claims.UserId, claims.SessionId, checkedToken.Labels));
        await next(context).ConfigureAwait(false);
    }

    /// <summary>
    /// The token of exactly one <c>Authorization</c> value of the form <c>Bearer &lt;token&gt;</c> (the scheme in any
    /// case), when it is not a server key (<c>ork_</c>), agent token (<c>ora_</c>) or CLI login token (<c>orl_</c>, spec 0031). Anything else belongs to other stages.
    /// </summary>
    internal static string? ReadToken(HttpRequest request)
    {
        if (request.Headers.Authorization is not { Count: 1 } values || values[0] is not { } value)
        {
            return null;
        }

        if (value.Length <= Bearer.Length || !value.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = value[Bearer.Length..];
        return token.Contains(' ', StringComparison.Ordinal)
            || token.StartsWith("ork_", StringComparison.Ordinal) || token.StartsWith("ora_", StringComparison.Ordinal) || token.StartsWith("orl_", StringComparison.Ordinal)
            ? null
            : token;
    }
}
