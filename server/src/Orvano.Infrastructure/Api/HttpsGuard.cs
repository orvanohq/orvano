using System.Net;
using Microsoft.AspNetCore.Http;

namespace Orvano.Infrastructure.Api;

/// <summary>
/// The HTTPS guard (spec 0010, AC-9; shared since spec 0063): plain HTTP is refused except to a loopback host. The
/// claim and the sign ins use it because the browser would drop the <c>Secure</c> cookie in silence; the OAuth server
/// for <c>/mcp</c> uses it because a code or token must never cross the network in clear.
/// </summary>
public static class HttpsGuard
{
    /// <summary>The request came over HTTPS, or over plain HTTP to <c>localhost</c>, a <c>.localhost</c> name or a loopback address.</summary>
    public static bool Allows(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.IsHttps)
        {
            return true;
        }

        var host = request.Host.Host;
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host is "127.0.0.1" or "[::1]" or "::1"
            || (IPAddress.TryParse(host.Trim('[', ']'), out var address) && (address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback)));
    }
}
