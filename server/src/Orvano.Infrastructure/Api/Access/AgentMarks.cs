using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Api.Access;

/// <summary>
/// Opens a <c>management</c> endpoint to agent tokens (spec 0033, AC-9). Without it an agent gets <c>403</c>
/// <c>auth.forbidden</c> on every <c>management</c> endpoint.
/// </summary>
/// <param name="Scope">The scope the agent must hold (a name from <see cref="ApiScopes.All"/>), or <see langword="null"/> for any live agent.</param>
public sealed record AllowsAgentsMetadata(string? Scope);

/// <summary>
/// Marks <c>agent_token.revoke_current</c>: the one change an agent may always make, even when its issuer is now a
/// viewer or its token may only dry run (spec 0033, AC-11 and AC-14).
/// </summary>
public sealed class AgentSelfRevokeMetadata
{
    /// <summary>The one instance.</summary>
    public static readonly AgentSelfRevokeMetadata Instance = new();

    private AgentSelfRevokeMetadata()
    {
    }
}

/// <summary>
/// Marks a <c>client</c> or <c>server</c> endpoint no agent token may call, whatever its scopes (spec 0097, SR-01): the
/// <c>Authorize</c> stage answers <c>403</c> <c>auth.forbidden</c> before the handler, dry run or not. For an operation whose
/// answer hands out a credential for someone else (a user's session) that an agent must never hold.
/// </summary>
public sealed class RefusesAgentsMetadata
{
    /// <summary>The one instance.</summary>
    public static readonly RefusesAgentsMetadata Instance = new();

    private RefusesAgentsMetadata()
    {
    }
}

/// <summary>
/// "This caller is an agent token", set on <c>HttpContext.Features</c> by the Ai module's stage in <c>Identify</c>
/// (spec 0033) beside the actor, <see cref="CallerScopes"/> and the issuer's <see cref="CallerRole"/>.
/// </summary>
/// <param name="Id">The token.</param>
/// <param name="IssuedBy">The account that issued it, whose live role caps the agent.</param>
/// <param name="DryRunOnly">Whether every change must be a dry run.</param>
/// <param name="ExpiresAt">When the token stops working (spec 0035: the overview shows it).</param>
public sealed record AgentCaller(AgentTokenId Id, AccountId IssuedBy, bool DryRunOnly, DateTimeOffset ExpiresAt);

/// <summary>The agent marks of spec 0033.</summary>
public static class AgentConventions
{
    /// <summary>
    /// An agent token holding <paramref name="scope"/> may call this <c>management</c> endpoint, within its issuer's role.
    /// Declares <c>auth.scope_required</c>. Throws when the scope is not one of <see cref="ApiScopes.All"/> (<c>admin</c>
    /// is not an endpoint scope), so a typo stops the host at startup.
    /// </summary>
    public static TBuilder AllowsAgents<TBuilder>(this TBuilder builder, string scope)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!ApiScopes.IsKnown(scope))
        {
            throw new ArgumentException($"'{scope}' is not an endpoint scope. Use one of ApiScopes.All.", nameof(scope));
        }

        return builder.WithMetadata(new AllowsAgentsMetadata(scope), new DeclaredErrorsMetadata([AccessErrors.ScopeRequired]));
    }

    /// <summary>Any live agent token may call this <c>management</c> endpoint, within its issuer's role.</summary>
    public static TBuilder AllowsAgents<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(new AllowsAgentsMetadata(null));
    }

    /// <summary>No agent token may call this endpoint (see <see cref="RefusesAgentsMetadata"/>).</summary>
    public static TBuilder RefusesAgents<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(RefusesAgentsMetadata.Instance);
    }

    /// <summary>Marks <c>agent_token.revoke_current</c> (see <see cref="AgentSelfRevokeMetadata"/>).</summary>
    public static TBuilder AgentSelfRevoke<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(AgentSelfRevokeMetadata.Instance);
    }

    /// <summary>The value of <c>x-orvano-agent-scope</c>: the scope, <c>none</c>, or <see langword="null"/> without a mark.</summary>
    public static string? ContractValueOf(IReadOnlyList<object> metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return metadata.OfType<AllowsAgentsMetadata>().LastOrDefault() is { } mark ? mark.Scope ?? "none" : null;
    }

    /// <summary>The agent caller of this request, or <see langword="null"/> when the caller is not an agent token.</summary>
    public static AgentCaller? AgentCallerOf(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Features.Get<AgentCaller>();
    }
}

/// <summary>
/// The agent mark rule of spec 0033 (AC-10), checked over built endpoints. <c>AgentCoverageTests</c> runs it on the real
/// host and fails the build on any line.
/// </summary>
public static class AgentCoverage
{
    /// <summary>One line per endpoint that breaks the rule; empty when every endpoint follows it.</summary>
    public static IReadOnlyList<string> Check(IEnumerable<EndpointDataSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var violations = new List<string>();
        foreach (var endpoint in sources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>())
        {
            var marks = endpoint.Metadata.GetOrderedMetadata<AllowsAgentsMetadata>();
            var route = "/" + (endpoint.RoutePattern.RawText ?? "").TrimStart('/');
            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [];
            var name = $"{string.Join(",", methods)} {route}";
            var surface = endpoint.Metadata.GetMetadata<SurfaceMetadata>()?.Surface;
            var refuses = endpoint.Metadata.GetMetadata<RefusesAgentsMetadata>() is not null;
            if (refuses && surface is not (ApiSurface.Client or ApiSurface.Server))
            {
                violations.Add($"{name} refuses agents but is not a client or server endpoint. A management endpoint refuses them by having no agent mark.");
            }

            // Spec 0097, SR-01: a secret shown once never reaches an agent. Where an agent can call the operation (a
            // client or server endpoint that needs a caller, or a management endpoint with an agent mark), the handler
            // withholds the secret from it (.WithholdsSecretFromAgents()) or the endpoint refuses agents.
            var reachable = surface is ApiSurface.Client or ApiSurface.Server
                ? endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null
                : marks.Count > 0;
            if (reachable
                && !refuses
                && endpoint.Metadata.GetMetadata<SecretResponseMetadata>() is not null
                && endpoint.Metadata.GetMetadata<SecretWithheldFromAgentsMetadata>() is null)
            {
                violations.Add($"{name} answers a secret shown once and an agent can call it. Add .WithholdsSecretFromAgents() (and answer an agent null) or .RefusesAgents().");
            }

            if (marks.Count == 0)
            {
                continue;
            }

            if (marks.Count > 1)
            {
                violations.Add($"{name} carries {marks.Count} agent marks. Keep exactly one.");
            }

            if (endpoint.Metadata.GetMetadata<SurfaceMetadata>()?.Surface != ApiSurface.Management)
            {
                violations.Add($"{name} allows agents but is not a management endpoint. Client and server endpoints take scope marks instead.");
            }

            if (endpoint.Metadata.GetMetadata<RequiresRoleMetadata>() is null)
            {
                violations.Add($"{name} allows agents but carries no role mark. Add .RequiresRole(...): the issuer's role caps the agent.");
            }

            if (endpoint.Metadata.GetMetadata<RequiresSessionMetadata>() is not null)
            {
                violations.Add($"{name} allows agents and is marked .RequiresSession(). An agent is never the caller's own account.");
            }

            if (endpoint.Metadata.GetMetadata<RequiresProjectMetadata>() is null && endpoint.RoutePattern.GetParameter("project_id") is null)
            {
                violations.Add($"{name} allows agents but acts in no project. Add .RequiresProject() or a {{project_id}} route value.");
            }

            if (marks[^1].Scope is { } scope && ApiScopes.IsRead(scope) && methods.Any(ApiPaths.IsMutating))
            {
                violations.Add($"{name} makes a change and allows agents with the read scope {scope}. A change needs a write scope.");
            }

            // Spec 0097, SR-11: a change takes a write scope, so a mark with no scope sits only on a read (or on the
            // token's own revoke, the one change any agent may make).
            if (marks[^1].Scope is null && methods.Any(ApiPaths.IsMutating) && endpoint.Metadata.GetMetadata<AgentSelfRevokeMetadata>() is null)
            {
                violations.Add($"{name} makes a change and allows agents with no scope. A change needs a write scope: use .AllowsAgents(ApiScopes.<Scope>).");
            }
        }

        return violations;
    }
}

/// <summary>
/// Marks a request property that holds agent scope names: the contract gives its items <c>AgentScopes.All</c> as their
/// enum (spec 0033). The server still checks every value itself.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AgentScopeListAttribute : Attribute;
