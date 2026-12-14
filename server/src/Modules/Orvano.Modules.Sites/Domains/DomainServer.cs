using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using Orvano.Modules.Sites.Serving;

namespace Orvano.Modules.Sites.Domains;

/// <summary>
/// The <c>domains</c> host branch (spec 0083, AC-9): every request Caddy's custom domain block forwards (it carries
/// <c>Orvano-Custom-Domain</c>) and every request whose host is in the domain host set, except an active function domain,
/// which the Functions module's <c>function_domains</c> branch answers. An active site domain is served exactly as its
/// site address is, through <see cref="SiteServer"/>; everything else answers the Sites server's plain <c>404</c>. Nothing
/// of the API is reachable here, no credential or cookie is read, and no cookie is set.
/// </summary>
internal sealed class DomainServer(DomainRoutes routes, SiteServer sites)
{
    /// <summary>The header Caddy's custom domain block sets on every request it forwards.</summary>
    public const string MarkerHeader = "Orvano-Custom-Domain";

    /// <summary>The branch's matcher: a memory read only.</summary>
    public bool Matches(HttpContext context)
    {
        if (context.Request.Headers.ContainsKey(MarkerHeader))
        {
            return true;
        }

        return routes.Find(context.Request.Headers.Host) is { IsActiveFunction: false };
    }

    public Task ServeAsync(HttpContext context)
    {
        var route = routes.Find(context.Request.Headers.Host);
        if (route is { Active: true, SiteName: { } site })
        {
            return sites.ServeAsync(context, new SiteLabel(site, route.DeploymentId), SiteAddressKind.Domain, route.ProjectId);
        }

        return NotFoundAsync(context);
    }

    /// <summary>The plain text <c>404</c> of the Sites server, with <c>nosniff</c>.</summary>
    public static async Task NotFoundAsync(HttpContext context)
    {
        var response = context.Response;
        var body = Encoding.UTF8.GetBytes("Not found\n");
        response.StatusCode = StatusCodes.Status404NotFound;
        response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        response.Headers.CacheControl = "no-cache";
        response.ContentType = "text/plain; charset=utf-8";
        response.ContentLength = body.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
