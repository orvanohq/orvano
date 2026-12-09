using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Orvano.Infrastructure.Api.InProcess;

/// <summary>The operation an in process request was sent for. Set only by <see cref="InProcessApi"/>, never from a header.</summary>
/// <param name="Operation">The operation name, such as <c>schema.get</c>.</param>
public sealed record InProcessOperationFeature(string Operation);

/// <summary>
/// "This request is an MCP tool call" (spec 0035, AC-15): set by the Ai module only, on the in process context, so no
/// HTTP header can claim it. Request logs carry it as <c>mcp_tool</c>; feature 79 stores it as "via MCP".
/// </summary>
/// <param name="Tool">The tool name.</param>
public sealed record McpToolCallFeature(string Tool);

/// <summary>
/// Runs right after routing in the in process branch only (spec 0035): a request whose matched endpoint is not the
/// operation it was sent for loses its endpoint, so it answers <c>404</c> <c>route.not_found</c> and no stage acts on it.
/// </summary>
internal sealed class InProcessOperationCheck(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        var expected = context.Features.Get<InProcessOperationFeature>()?.Operation;
        var matched = context.GetEndpoint()?.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName;
        if (expected is null || !string.Equals(expected, matched, StringComparison.Ordinal))
        {
            context.SetEndpoint(null);
            context.Request.RouteValues.Clear();
        }

        return next(context);
    }
}
