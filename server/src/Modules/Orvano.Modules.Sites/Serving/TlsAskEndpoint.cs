using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Outbound;
using Orvano.Modules.Sites.Domains;
using Orvano.Modules.Sites.Sites;

namespace Orvano.Modules.Sites.Serving;

/// <summary>
/// <c>GET /sites/tls/ask?domain=&lt;host&gt;</c> (spec 0076, AC-13), outside <c>/v1</c> and the contract: Caddy's
/// <c>on_demand_tls</c> asks it before issuing a certificate. It answers <c>200</c> only for a site address whose route
/// exists (a preview only with <c>Sites:Tls:AskPreviews</c> or a local sites host), or for an active custom domain
/// (spec 0083, AC-11), else <c>404</c>, in plain text. It answers only a caller on Orvano's own network (an unknown,
/// loopback or private address); it takes no rate limit, and a custom domain miss costs at most one host set read a second.
/// Caddy's blocks all answer <c>404</c> on this path.
/// </summary>
internal static class TlsAskEndpoint
{
    public const string Path = "/sites/tls/ask";

    public static void Map(IEndpointRouteBuilder root) =>
        root.MapGet(Path, HandleAsync).WithDisplayName("Sites TLS ask");

    private static async Task<IResult> HandleAsync(HttpContext context, SiteAddresses addresses, RouteCache routes, DomainRoutes domains, SitesMetrics metrics,
        IOptions<SitesOptions> options)
    {
        var domain = context.Request.Query["domain"];
        if (!FromOwnNetwork(context) || domain.Count != 1 || string.IsNullOrEmpty(domain[0]))
        {
            return Plain(StatusCodes.Status404NotFound, "no");
        }

        if (addresses.Base is not { } sites || sites.Match(domain[0]) is not { } label)
        {
            var approved = await IsActiveDomainAsync(domain[0]!, domains, options.Value.Domains, context.RequestAborted).ConfigureAwait(false);
            metrics.TlsAsk("domain", approved);
            return approved ? Plain(StatusCodes.Status200OK, "ok") : Plain(StatusCodes.Status404NotFound, "no");
        }

        if (label.Deployment is not null && !options.Value.Tls.AskPreviews && !sites.IsLocalHost)
        {
            return Plain(StatusCodes.Status404NotFound, "no");
        }

        var route = await routes.FindAsync(label, context.RequestAborted).ConfigureAwait(false);
        metrics.TlsAsk("site", route is not null);
        return route is null ? Plain(StatusCodes.Status404NotFound, "no") : Plain(StatusCodes.Status200OK, "ok");
    }

    /// <summary>An active custom domain, from the host set; a miss reads the set again at most once a second (AC-11).</summary>
    private static async Task<bool> IsActiveDomainAsync(string value, DomainRoutes domains, SiteDomainOptions settings, CancellationToken cancellationToken)
    {
        if (!DomainNames.TryNormalize(value, settings.AllowLocalNames, out var name, out _))
        {
            return false;
        }

        if (domains.Find(name) is { Active: true })
        {
            return true;
        }

        await domains.RefreshNowAsync(cancellationToken).ConfigureAwait(false);
        return domains.Find(name) is { Active: true };
    }

    /// <summary>An unknown (in memory), loopback or private caller: Orvano's own network, never the internet.</summary>
    private static bool FromOwnNetwork(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is null)
        {
            return true;
        }

        address = OutboundAddressRule.Embedded(address);
        return System.Net.IPAddress.IsLoopback(address) || !OutboundAddressRule.Strict.IsAllowed(address);
    }

    private static IResult Plain(int status, string text) => Results.Text(text + "\n", "text/plain; charset=utf-8", statusCode: status);
}
