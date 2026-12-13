using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Orvano.Wire.Mcp;

namespace Orvano.Infrastructure.Api.Conventions;

/// <summary>
/// Makes an operation an MCP tool (spec 0035, AC-4). The contract exports it as the operation extension <c>x-mcp</c>, and
/// the MCP server builds the tool from the contract alone.
/// </summary>
/// <param name="Name">The tool name, matching <c>^[a-z][a-z0-9_]{2,63}$</c>.</param>
/// <param name="Title">A short title for people, at most 60 characters.</param>
/// <param name="Description">What the tool does, when to use it, the input grammar, what comes back and what to call next, written for a model (40 to 2,000 characters).</param>
/// <param name="Destructive">The operation can remove data (never on a <c>GET</c>).</param>
public sealed record McpToolMetadata(string Name, string Title, string Description, bool Destructive);

/// <summary>
/// Marks a secret response operation that answers an agent caller with its secret left out (spec 0067, AC-8, AC-9): the
/// handler sends <c>null</c> in its place whenever the actor is an agent, so the operation may be an MCP tool. The contract
/// exports it as <c>x-mcp.secret_withheld</c>.
/// </summary>
public sealed class SecretWithheldFromAgentsMetadata
{
    internal static readonly SecretWithheldFromAgentsMetadata Instance = new();

    private SecretWithheldFromAgentsMetadata()
    {
    }
}

/// <summary>The MCP mark of spec 0035.</summary>
public static class McpConventions
{
    /// <summary>
    /// Says that this secret response operation answers an agent with its secret left out (spec 0067). Only beside
    /// <c>.WithSecretResponse()</c> (<see cref="McpCoverage"/>); the handler keeps the promise.
    /// </summary>
    public static TBuilder WithholdsSecretFromAgents<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(SecretWithheldFromAgentsMetadata.Instance);
    }

    /// <summary>Makes this operation the MCP tool <paramref name="name"/>. <c>McpTools.Lint</c> checks the mark on the contract.</summary>
    public static TBuilder McpTool<TBuilder>(this TBuilder builder, string name, string title, string description, bool destructive = false)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!McpTools.IsValidName(name))
        {
            throw new ArgumentException($"'{name}' is not a valid tool name: use ^[a-z][a-z0-9_]{{2,63}}$.", nameof(name));
        }

        return builder.WithMetadata(new McpToolMetadata(name, title, description, destructive));
    }
}

/// <summary>
/// The endpoint side of the MCP mark rule (spec 0035, AC-4): at most one mark per endpoint, and never on an endpoint the
/// contract leaves out. <c>McpTools.Lint</c> checks the rest on the contract document; <c>McpCoverageTests</c> runs both.
/// </summary>
public static class McpCoverage
{
    /// <summary>One line per endpoint that breaks the rule; empty when every endpoint follows it.</summary>
    public static IReadOnlyList<string> Check(IEnumerable<EndpointDataSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var violations = new List<string>();
        foreach (var endpoint in sources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>())
        {
            var marks = endpoint.Metadata.GetOrderedMetadata<McpToolMetadata>();
            var withheld = endpoint.Metadata.GetMetadata<SecretWithheldFromAgentsMetadata>() is not null;
            if (marks.Count == 0 && !withheld)
            {
                continue;
            }

            var route = "/" + (endpoint.RoutePattern.RawText ?? "").TrimStart('/');
            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [];
            var name = $"{string.Join(",", methods)} {route}";
            if (withheld && endpoint.Metadata.GetMetadata<SecretResponseMetadata>() is null)
            {
                violations.Add($"{name} withholds a secret from agents but has no secret response. Add .WithSecretResponse() or drop .WithholdsSecretFromAgents().");
            }

            if (marks.Count == 0)
            {
                continue;
            }

            if (marks.Count > 1)
            {
                violations.Add($"{name} carries {marks.Count} MCP marks. Keep exactly one.");
            }

            if (!ApiPaths.IsV1(route))
            {
                violations.Add($"{name} is an MCP tool outside /v1. A tool must be a contract operation.");
            }

            if (endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is not null)
            {
                violations.Add($"{name} is an MCP tool and anonymous. A tool runs as the agent token.");
            }
        }

        return violations;
    }
}
