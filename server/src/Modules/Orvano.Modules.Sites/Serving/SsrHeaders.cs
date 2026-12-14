using System.Text;
using Microsoft.AspNetCore.Http;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Sites.Serving;

/// <summary>
/// The header rules of an SSR forward (spec 0082, AC-8 and the security model), pure: what goes to the instance and what
/// comes back to the client.
/// </summary>
internal static class SsrHeaders
{
    public const int MaxRequestHeaders = 100;

    public const int MaxRequestHeaderBytes = 32 * 1024;

    public const int MaxTargetBytes = 8 * 1024;

    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer", "Transfer-Encoding", "Upgrade",
    };

    private static readonly HashSet<string> RequestDropped = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Forwarded", "X-Real-IP", "Expect", Domains.DomainServer.MarkerHeader,
    };

    /// <summary>
    /// The request headers for the instance, or null when they pass <see cref="MaxRequestHeaders"/> or
    /// <see cref="MaxRequestHeaderBytes"/>: hop by hop, <c>Forwarded</c>, <c>X-Forwarded-*</c>, <c>X-Real-IP</c>, <c>Expect</c> and
    /// Caddy's custom domain marker (spec 0083) removed, then the three <c>X-Forwarded-*</c> set from what Orvano established.
    /// </summary>
    public static List<SandboxHeader>? ForRequest(IHeaderDictionary headers, string? clientAddress, string scheme, string host)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var named = ConnectionNamed(headers);
        var result = new List<SandboxHeader>();
        var bytes = 0;
        foreach (var (name, values) in headers)
        {
            if (HopByHop.Contains(name) || RequestDropped.Contains(name) || named.Contains(name)
                || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) || name.StartsWith(':'))
            {
                continue;
            }

            foreach (var value in values)
            {
                if (value is null)
                {
                    continue;
                }

                result.Add(new SandboxHeader(name, value));
                bytes += Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(value) + 4;
            }
        }

        if (clientAddress is not null)
        {
            result.Add(new SandboxHeader("X-Forwarded-For", clientAddress));
        }

        result.Add(new SandboxHeader("X-Forwarded-Proto", scheme));
        result.Add(new SandboxHeader("X-Forwarded-Host", host));
        return result.Count > MaxRequestHeaders || bytes > MaxRequestHeaderBytes ? null : result;
    }

    /// <summary>
    /// Whether an answer header is passed to the client: not hop by hop, not <c>Alt-Svc</c>, and a <c>Set-Cookie</c> only
    /// when <see cref="CookieAllowed"/>.
    /// </summary>
    public static bool Passes(string name, IReadOnlySet<string> connectionNamed) =>
        !HopByHop.Contains(name) && !connectionNamed.Contains(name) && !name.Equals("Alt-Svc", StringComparison.OrdinalIgnoreCase)
        && !name.StartsWith(':');

    /// <summary>The names an answer's <c>Connection</c> header lists, which go with it.</summary>
    public static HashSet<string> ConnectionNamed(IEnumerable<SandboxHeader> headers)
    {
        var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers)
        {
            if (header.Name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
            {
                AddTokens(named, header.Value);
            }
        }

        return named;
    }

    /// <summary>
    /// Whether a <c>Set-Cookie</c> may reach the client: its name does not start with <c>__Host-orvano</c> or
    /// <c>__Secure-orvano</c>, and its <c>Domain</c>, when it has one, names the request's own host (a leading dot
    /// ignored, compared without case).
    /// </summary>
    public static bool CookieAllowed(string setCookie, string requestHost)
    {
        ArgumentNullException.ThrowIfNull(setCookie);
        var parts = setCookie.Split(';');
        var name = parts[0].Split('=', 2)[0].Trim();
        if (name.StartsWith("__Host-orvano", StringComparison.OrdinalIgnoreCase) || name.StartsWith("__Secure-orvano", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = HostOnly(requestHost);
        foreach (var part in parts.Skip(1))
        {
            var pair = part.Split('=', 2);
            if (!pair[0].Trim().Equals("Domain", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var domain = pair.Length > 1 ? pair[1].Trim().TrimStart('.') : "";
            if (!domain.Equals(host, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The request target as received, split into its path and query; null when it is not origin form.</summary>
    public static (string Path, string? Query)? Target(string rawTarget)
    {
        if (rawTarget.Length == 0 || rawTarget[0] != '/')
        {
            return null;
        }

        var mark = rawTarget.IndexOf('?', StringComparison.Ordinal);
        return mark < 0 ? (rawTarget, null) : (rawTarget[..mark], rawTarget[(mark + 1)..]);
    }

    private static HashSet<string> ConnectionNamed(IHeaderDictionary headers)
    {
        var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in headers.Connection)
        {
            AddTokens(named, value);
        }

        return named;
    }

    private static void AddTokens(HashSet<string> named, string? value)
    {
        foreach (var token in (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            named.Add(token);
        }
    }

    private static string HostOnly(string host)
    {
        if (host.StartsWith('['))
        {
            var end = host.IndexOf(']', StringComparison.Ordinal);
            return end > 0 ? host[..(end + 1)] : host;
        }

        var colon = host.LastIndexOf(':');
        return colon > 0 ? host[..colon] : host;
    }
}
