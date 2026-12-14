using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Orvano.Modules.Sites.Sites;

namespace Orvano.Modules.Sites.Serving;

/// <summary>
/// <c>GET /sites/tls/ask?domain=&lt;host&gt;</c> (spec 0076, AC-13), outside <c>/v1</c> and the contract: Caddy's
/// <c>on_demand_tls</c> asks it before issuing a certificate. It answers <c>200</c> only for a site address whose route
/// exists (a preview only with <c>Sites:Tls:AskPreviews</c> or a local sites host), else <c>404</c>, in plain text. It
/// takes no rate limit: Caddy calls it from one address. Caddy's public block answers <c>404</c> on this path.
/// </summary>
internal static class TlsAskEndpoint
{
    public const string Path = "/sites/tls/ask";

    public static void Map(IEndpointRouteBuilder root) =>
        root.MapGet(Path, HandleAsync).WithDisplayName("Sites TLS ask");

    private static async Task<IResult> HandleAsync(HttpContext context, SiteAddresses addresses, RouteCache routes, IOptions<SitesOptions> options)
    {
        var domain = context.Request.Query["domain"];
        if (addresses.Base is not { } sites || domain.Count != 1 || sites.Match(domain[0]) is not { } label)
        {
            return Plain(StatusCodes.Status404NotFound, "no");
        }

        if (label.Deployment is not null && !options.Value.Tls.AskPreviews && !sites.IsLocalHost)
        {
            return Plain(StatusCodes.Status404NotFound, "no");
        }

        var route = await routes.FindAsync(label, context.RequestAborted).ConfigureAwait(false);
        return route is null ? Plain(StatusCodes.Status404NotFound, "no") : Plain(StatusCodes.Status200OK, "ok");
    }

    private static IResult Plain(int status, string text) => Results.Text(text + "\n", "text/plain; charset=utf-8", statusCode: status);
}
