using System.Globalization;
using System.Text;

namespace Orvano.Executor.Egress;

/// <summary>
/// The API route (spec 0062, AC-16): how a run container reaches orvano's <c>/v1/</c> API through the egress proxy. A
/// plain <c>http://</c> request to <c>Egress:ApiHost</c> is checked here and rewritten for <c>Egress:ApiUpstream</c>.
/// </summary>
internal static class ApiRoute
{
    /// <summary>The headers the route removes on top of the parser's hop by hop and <c>Proxy-*</c> removals.</summary>
    private static readonly HashSet<string> Dropped = new(StringComparer.OrdinalIgnoreCase) { "Forwarded", "X-Real-Ip", "Orvano-Client-Ip" };

    /// <summary>
    /// Whether the path of <paramref name="pathAndQuery"/> may pass: it starts <c>/v1/</c> and, before any decoding, holds
    /// no <c>.</c> or <c>..</c> segment, no <c>//</c>, no <c>\</c> and no <c>%2e</c>, <c>%2f</c> or <c>%5c</c> in any case.
    /// </summary>
    public static bool IsAllowedPath(string pathAndQuery)
    {
        ArgumentNullException.ThrowIfNull(pathAndQuery);
        var query = pathAndQuery.IndexOf('?', StringComparison.Ordinal);
        var path = query < 0 ? pathAndQuery : pathAndQuery[..query];
        if (!path.StartsWith("/v1/", StringComparison.Ordinal)
            || path.Contains("//", StringComparison.Ordinal)
            || path.Contains('\\', StringComparison.Ordinal)
            || path.Contains("%2e", StringComparison.OrdinalIgnoreCase)
            || path.Contains("%2f", StringComparison.OrdinalIgnoreCase)
            || path.Contains("%5c", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !path.Split('/').Any(segment => segment is "." or "..");
    }

    /// <summary>Whether the route removes a header the parser kept: <c>Forwarded</c>, <c>X-Forwarded-*</c>, <c>X-Real-Ip</c>, <c>Proxy-*</c> and <c>Orvano-Client-Ip</c>.</summary>
    public static bool IsDropped(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Dropped.Contains(name)
            || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The head sent to <paramref name="upstream"/>: origin form, the kept headers, <c>Host</c> the upstream's authority,
    /// <c>Content-Length</c> and <c>Connection: close</c>.
    /// </summary>
    public static byte[] UpstreamHead(EgressRequest request, Uri upstream)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(upstream);
        var head = new StringBuilder();
        head.Append(request.Method).Append(' ').Append(request.PathAndQuery).Append(" HTTP/1.1\r\n");
        foreach (var (name, value) in request.Headers)
        {
            if (!IsDropped(name))
            {
                head.Append(name).Append(": ").Append(value).Append("\r\n");
            }
        }

        head.Append("Host: ").Append(upstream.Authority).Append("\r\n");
        if (request.ContentLength > 0 || request.Method is "POST" or "PUT" or "PATCH")
        {
            head.Append("Content-Length: ").Append(request.ContentLength.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }

        head.Append("Connection: close\r\n\r\n");
        return Encoding.ASCII.GetBytes(head.ToString());
    }
}
