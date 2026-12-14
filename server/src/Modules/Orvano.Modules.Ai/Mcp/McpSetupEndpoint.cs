using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Modules.Ai.OAuth;
using Orvano.Wire.Api;
using Orvano.Wire.Mcp;

namespace Orvano.Modules.Ai.Mcp;

/// <summary>
/// <c>GET /v1/mcp_setup</c> (spec 0080, AC-6): the settings the console's Connect your AI card and Setup page build their
/// commands from. Every member may read it; it acts in no project and writes nothing.
/// </summary>
internal static class McpSetupEndpoint
{
    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/mcp_setup", Get)
            .WithSurface(ApiSurface.Management)
            .RequiresRole(ApiRole.Viewer)
            .WithName("mcp_setup.get")
            .WithSummary("Get how an editor connects to this instance's MCP server: whether it is on, whether browser sign in is on, and its address.");
    }

    private static Ok<McpSetup> Get(PublicUrl publicUrl, IOptionsMonitor<AiOptions> options)
    {
        var current = options.CurrentValue;
        var origin = publicUrl.Origin;
        return TypedResults.Ok(new McpSetup(current.Mcp.Enabled, OAuthEndpoints.IsEnabled(current), origin, origin + ApiPaths.Mcp));
    }
}
