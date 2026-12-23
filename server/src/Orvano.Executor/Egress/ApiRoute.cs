using System.Globalization;
using System.Text;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Egress;

/// <summary>
/// The API route (spec 0062, AC-16): how a run container reaches orvano's <c>/v1/</c> API through the egress proxy. A
/// plain <c>http://</c> request to <c>Egress:ApiHost</c> is checked here and rewritten for <c>Egress:ApiUpstream</c>.
/// </summary>
internal static class ApiRoute
{
    /// <summary>The headers the route removes on top of the parser's hop by hop and <c>Proxy-*</c> removals.</summary>
    private static readonly HashSet<string> Dropped = new(StringComparer.OrdinalIgnoreCase) { "Forwarded", "X-Real-Ip", "Orvano-Client-Ip", SandboxSource.Header };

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

    /// <summary>The first byte of a TLS record carrying a handshake: a tunnel that starts with it is closed unanswered.</summary>
    public const byte TlsHandshake = 0x16;

    /// <summary>
    /// The head of the one request inside a <c>CONNECT</c> tunnel to the API host, in the absolute form the parser checks:
    /// an origin form target (<c>/v1/...</c>) gains <c>http://</c> and the authority its <c>Host</c> header names, so the
    /// parser checks that authority and the proxy then holds it to the API host on port 80. An absolute form head is kept
    /// as it is. Null for a head with no request line target, or an origin form one with no <c>Host</c>.
    /// </summary>
    public static byte[]? AbsoluteForm(byte[] head)
    {
        ArgumentNullException.ThrowIfNull(head);
        var space = Array.IndexOf(head, (byte)' ');
        if (space <= 0 || space + 1 >= head.Length)
        {
            return null;
        }

        if (head[space + 1] != (byte)'/')
        {
            return head;
        }

        var host = Encoding.ASCII.GetString(head).Split("\r\n").Skip(1)
            .Select(line => line.Split(':', 2))
            .FirstOrDefault(parts => parts.Length == 2 && parts[0].Equals("Host", StringComparison.OrdinalIgnoreCase))?[1].Trim(' ', '\t');
        if (string.IsNullOrEmpty(host) || host.Any(c => c is '/' or '?' or '#' or '@' or ' ' or '\\'))
        {
            return null;
        }

        return [.. head.AsSpan(0, space + 1), .. Encoding.ASCII.GetBytes("http://" + host), .. head.AsSpan(space + 1)];
    }

    /// <summary>Whether the route removes a header the parser kept: <c>Forwarded</c>, <c>X-Forwarded-*</c>, <c>X-Real-Ip</c>, <c>Proxy-*</c>, <c>Orvano-Client-Ip</c> and <c>Orvano-Sandbox-Source</c>.</summary>
    public static bool IsDropped(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Dropped.Contains(name)
            || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The head sent to <paramref name="upstream"/>: origin form, the kept headers, <c>Host</c> the upstream's authority,
    /// <c>Content-Length</c>, <c>Connection: close</c> and the signed <paramref name="source"/> (spec 0101, AC-1).
    /// </summary>
    public static byte[] UpstreamHead(EgressRequest request, Uri upstream, string source)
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

        head.Append(SandboxSource.Header).Append(": ").Append(source).Append("\r\n");
        head.Append("Connection: close\r\n\r\n");
        return Encoding.ASCII.GetBytes(head.ToString());
    }
}
