using Microsoft.AspNetCore.Http;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.InProcess;

namespace Orvano.Infrastructure.Api.Access;

/// <summary>The one builder of the <see cref="ApprovalAgent"/> an owning module hands the approval queue (spec 0061, AC-3; spec 0067).</summary>
public static class ApprovalAgents
{
    /// <summary>
    /// The calling agent as its identify stage checked it: the token, its name, its issuer and expiry, and <c>mcp</c> when
    /// the request came through <c>/mcp</c>, else <c>api</c>. Throws when the caller is not an agent token.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="tenant">The request's tenant context, whose actor names the token.</param>
    public static ApprovalAgent From(HttpContext context, ITenantContext tenant)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tenant);
        var caller = context.AgentCallerOf() ?? throw new InvalidOperationException("An agent actor has no agent caller.");
        var via = context.Features.Get<InProcessOperationFeature>() is null ? "api" : "mcp";
        return new ApprovalAgent(caller.Id, tenant.Actor.Name ?? caller.Id.ToString(), caller.IssuedBy, caller.ExpiresAt, via);
    }
}
