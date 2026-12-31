using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Npgsql;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>
/// The OAuth server's routes outside <c>/v1</c> (spec 0063, "API surface"), mapped on the host's root: the two
/// discovery documents, <c>/oauth/register</c>, <c>/oauth/authorize</c> and <c>/oauth/token</c>. Only stages 1 to 5 run
/// on them; each answers OAuth JSON errors itself. Not in the contract (<c>OAuthRouteTests</c> pins them).
/// </summary>
internal static class OAuthEndpoints
{
    public const string ResourceMetadataPath = "/.well-known/oauth-protected-resource";
    public const string ResourceMetadataMcpPath = "/.well-known/oauth-protected-resource/mcp";
    public const string ServerMetadataPath = "/.well-known/oauth-authorization-server";
    public const string RegisterPath = "/oauth/register";
    public const string AuthorizePath = "/oauth/authorize";
    public const string TokenPath = "/oauth/token";

    /// <summary>Every route of this spec outside <c>/v1</c>, for the route pin.</summary>
    public static IReadOnlyList<string> Paths { get; } = [ResourceMetadataMcpPath, ResourceMetadataPath, ServerMetadataPath, RegisterPath, AuthorizePath, TokenPath];

    public static void Map(IEndpointRouteBuilder root)
    {
        root.MapGet(ResourceMetadataMcpPath, OAuthMetadata.ResourceAsync).WithDisplayName("OAuth protected resource metadata");
        root.MapGet(ResourceMetadataPath, OAuthMetadata.ResourceAsync).WithDisplayName("OAuth protected resource metadata (root)");
        root.MapGet(ServerMetadataPath, OAuthMetadata.ServerAsync).WithDisplayName("OAuth authorization server metadata");
        root.MapPost(RegisterPath, RegisterEndpoint.HandleAsync).WithDisplayName("OAuth client registration");
        root.MapGet(AuthorizePath, AuthorizeEndpoint.HandleAsync).WithDisplayName("OAuth authorization").ServedOnConsoleHost();
        root.MapPost(TokenPath, TokenEndpoint.HandleAsync).WithDisplayName("OAuth token");
        foreach (var path in (string[])[ResourceMetadataMcpPath, ResourceMetadataPath, ServerMetadataPath, RegisterPath, TokenPath])
        {
            root.MapMethods(path, [HttpMethods.Options], PreflightAsync).WithDisplayName("OAuth CORS preflight");
        }
    }

    /// <summary>Whether the OAuth server answers: both <c>Ai:OAuth:Enabled</c> and <c>Ai:Mcp:Enabled</c> (AC-2).</summary>
    public static bool IsEnabled(AiOptions options) => options.OAuth.Enabled && options.Mcp.Enabled;

    /// <summary>
    /// The common start of every route: <see langword="false"/> after answering <c>404</c> when the server is off. Also
    /// sets the CORS answer of the routes a client reads from a browser (AC-2).
    /// </summary>
    public static async Task<bool> StartAsync(HttpContext context, bool cors)
    {
        var options = context.RequestServices.GetRequiredService<IOptionsMonitor<AiOptions>>().CurrentValue;
        if (!IsEnabled(options))
        {
            await ProblemWriter.For(context).WriteAsync(context, PlatformErrors.RouteNotFound, $"No route matches {context.Request.Method} {context.Request.Path}.")
                .ConfigureAwait(false);
            return false;
        }

        if (cors)
        {
            context.Response.Headers[HeaderNames.AccessControlAllowOrigin] = "*";
        }

        return true;
    }

    /// <summary>
    /// A database outage on an OAuth route answers <c>503</c> <c>temporarily_unavailable</c> with <c>Retry-After: 5</c>
    /// (spec 0063, "Routes outside /v1"); any other exception goes on to stage 3.
    /// </summary>
    public static bool IsOutage(Exception exception) =>
        exception is NpgsqlException or TimeoutException || exception.InnerException is NpgsqlException or TimeoutException;

    /// <summary>The OAuth answer to a database outage.</summary>
    public static Task OutageAsync(HttpContext context) =>
        OAuthJson.ErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "temporarily_unavailable", "The server cannot answer right now. Try again shortly.", 5);

    private static async Task PreflightAsync(HttpContext context)
    {
        if (!await StartAsync(context, cors: true).ConfigureAwait(false))
        {
            return;
        }

        var headers = context.Response.Headers;
        headers[HeaderNames.AccessControlAllowMethods] = "GET, POST, OPTIONS";
        headers[HeaderNames.AccessControlAllowHeaders] = "Content-Type, Authorization, MCP-Protocol-Version";
        headers[HeaderNames.AccessControlMaxAge] = "600";
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }
}

/// <summary>The two discovery documents (spec 0063, AC-1, AC-2), built from <c>Api:PublicUrl</c>, never the request's host.</summary>
internal static class OAuthMetadata
{
    /// <summary>The OAuth server's documentation page.</summary>
    public const string DocsPath = "/docs/start/mcp-oauth/";

    public static async Task ResourceAsync(HttpContext context, PublicUrl publicUrl)
    {
        if (!await OAuthEndpoints.StartAsync(context, cors: true).ConfigureAwait(false))
        {
            return;
        }

        var origin = publicUrl.Origin;
        context.Response.Headers[HeaderNames.CacheControl] = "public, max-age=300";
        await OAuthJson.WriteAsync(context, StatusCodes.Status200OK,
            new ResourceMetadataBody(origin + ApiPaths.Mcp, [origin], AgentScopes.All, ["header"], "Orvano", origin + DocsPath),
            OAuthJsonContext.Default.ResourceMetadataBody, noStore: false).ConfigureAwait(false);
    }

    public static async Task ServerAsync(HttpContext context, PublicUrl publicUrl)
    {
        if (!await OAuthEndpoints.StartAsync(context, cors: true).ConfigureAwait(false))
        {
            return;
        }

        var origin = publicUrl.Origin;
        context.Response.Headers[HeaderNames.CacheControl] = "public, max-age=300";
        await OAuthJson.WriteAsync(context, StatusCodes.Status200OK,
            new ServerMetadataBody(origin, origin + OAuthEndpoints.AuthorizePath, origin + OAuthEndpoints.TokenPath, origin + OAuthEndpoints.RegisterPath,
                AgentScopes.All, ["code"], ["query"], ["authorization_code"], ["none"], ["S256"], true, true, origin + DocsPath),
            OAuthJsonContext.Default.ServerMetadataBody, noStore: false).ConfigureAwait(false);
    }
}

/// <summary>The scopes the <c>/mcp</c> challenge suggests (spec 0063, AC-3): those today's tools need.</summary>
internal static class OAuthScopes
{
    public const string McpDefault = "database.read database.write";
}
