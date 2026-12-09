using Microsoft.AspNetCore.Http;

namespace Orvano.Infrastructure.Api;

/// <summary>Which part of the host a path belongs to.</summary>
public static class ApiPaths
{
    /// <summary>The root of the API.</summary>
    public const string V1 = "/v1";

    /// <summary>The MCP endpoint (spec 0035), the second route outside <c>/v1</c>.</summary>
    public const string Mcp = "/mcp";

    /// <summary>The root of the console files.</summary>
    public const string Console = "/console";

    /// <summary>
    /// The path is <c>/v1</c> or starts with <c>/v1/</c>, in any case: routing matches route literals ignoring case, so
    /// a case sensitive test would let <c>/V1/...</c> reach an endpoint past every <c>/v1</c> stage.
    /// </summary>
    public static bool IsV1(PathString path) => path.StartsWithSegments(V1, StringComparison.OrdinalIgnoreCase);

    /// <summary>The path is exactly <c>/mcp</c>, in any case, with or without a trailing slash.</summary>
    public static bool IsMcp(PathString path) =>
        path.Equals(Mcp, StringComparison.OrdinalIgnoreCase) || path.Equals(Mcp + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>The path is <c>/console</c> or starts with <c>/console/</c>, in any case, like <see cref="IsV1"/>.</summary>
    public static bool IsConsole(PathString path) => path.StartsWithSegments(Console, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The endpoint the request matched, when it is a real <c>/v1</c> endpoint: one whose route pattern or request path
    /// is under <c>/v1</c>, in any case. Routing's own 405 endpoint (no route, no surface) is none, so spec 0006's answer
    /// stays. Shared by every stage in <c>Identify</c> and <c>Authorize</c> (specs 0010 and 0013).
    /// </summary>
    public static Endpoint? MatchedV1Endpoint(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.GetEndpoint() is not { } endpoint)
        {
            return null;
        }

        var surface = endpoint.Metadata.GetMetadata<Conventions.SurfaceMetadata>()?.Surface;
        var routed = endpoint is Microsoft.AspNetCore.Routing.RouteEndpoint route && IsV1("/" + (route.RoutePattern.RawText ?? "").TrimStart('/'));
        if (surface is null && !routed)
        {
            return null;
        }

        return routed || IsV1(context.Request.Path) ? endpoint : null;
    }

    /// <summary>A changing method: <c>POST</c>, <c>PATCH</c> or <c>DELETE</c>.</summary>
    public static bool IsMutating(string method) =>
        HttpMethods.IsPost(method) || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);
}
