using System.Text;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>The redirect URI rules of spec 0063, AC-6, and the parameters appended to one (AC-8, AC-11).</summary>
internal static class RedirectUris
{
    public const int MaxLength = 2_000;

    private static readonly HashSet<string> RefusedSchemes = new(StringComparer.Ordinal)
    {
        "javascript", "data", "vbscript", "file", "about", "blob", "filesystem", "view-source", "ftp", "ws", "wss",
        "mailto", "tel", "sms", "intent", "http", "https",
    };

    private static readonly string[] LoopbackHosts = ["localhost", "127.0.0.1", "[::1]"];

    /// <summary>Whether a redirect URI has an allowed form: <c>https</c>, loopback <c>http</c> or a private use scheme.</summary>
    public static bool IsValid(string? value)
    {
        if (value is null || value.Length is 0 or > MaxLength || value.Contains('#', StringComparison.Ordinal) || value.Any(char.IsWhiteSpace)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        var scheme = SchemeOf(value);
        if (scheme is null)
        {
            return false;
        }

        if (scheme == "https")
        {
            return uri.Host.Length > 0;
        }

        if (scheme == "http")
        {
            return LoopbackHostOf(value) is not null;
        }

        return IsPrivateScheme(scheme);
    }

    /// <summary>
    /// Whether the sent redirect URI matches a registered one: equal as text, or both <c>http</c> on the same loopback
    /// host with equal path and query and any port from 1 to 65535 sent (RFC 8252 section 7.3).
    /// </summary>
    public static bool Matches(string sent, string registered)
    {
        if (string.Equals(sent, registered, StringComparison.Ordinal))
        {
            return true;
        }

        if (LoopbackParts(sent) is not { } a || LoopbackParts(registered) is not { } b)
        {
            return false;
        }

        return a.Host == b.Host && a.Tail == b.Tail && a.Port is { } port && port is >= 1 and <= 65535;
    }

    /// <summary>Whether a list of registered redirect URIs holds a match for the sent one.</summary>
    public static bool AnyMatches(string sent, IEnumerable<string> registered) => registered.Any(r => Matches(sent, r));

    /// <summary>Whether the redirect URI is <c>http</c> on a loopback host.</summary>
    public static bool IsLoopback(string value) => LoopbackParts(value) is not null;

    /// <summary>
    /// What the consent page shows as the destination: <c>scheme://host[:port]</c> in ASCII for <c>http</c> and
    /// <c>https</c>, <c>scheme:</c> for a private use scheme.
    /// </summary>
    public static string OriginOf(string value)
    {
        var uri = new Uri(value, UriKind.Absolute);
        var scheme = SchemeOf(value) ?? uri.Scheme;
        if (scheme is not ("http" or "https"))
        {
            return scheme + ":";
        }

        var host = uri.IdnHost.ToLowerInvariant();
        if (host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('['))
        {
            host = $"[{host}]";
        }

        return uri.IsDefaultPort ? $"{scheme}://{host}" : $"{scheme}://{host}:{uri.Port}";
    }

    /// <summary>The URI with the parameters appended, with <c>&amp;</c> when it already holds a query, else <c>?</c>.</summary>
    public static string Append(string uri, IEnumerable<(string Name, string? Value)> parameters)
    {
        var builder = new StringBuilder(uri);
        var separator = uri.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        foreach (var (name, value) in parameters)
        {
            if (value is null)
            {
                continue;
            }

            builder.Append(separator).Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }

        return builder.ToString();
    }

    // The scheme as written, lowercase only: an upper case scheme is refused, so what matches is what was sent.
    private static string? SchemeOf(string value)
    {
        var colon = value.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0)
        {
            return null;
        }

        var scheme = value[..colon];
        return scheme[0] is >= 'a' and <= 'z' && scheme.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '.' or '-') ? scheme : null;
    }

    private static bool IsPrivateScheme(string scheme) => !RefusedSchemes.Contains(scheme);

    private static string? LoopbackHostOf(string value) => LoopbackParts(value)?.Host;

    // Splits http://<loopback host>[:port]<rest> as text, so nothing is normalized before the comparison.
    private static (string Host, int? Port, string Tail)? LoopbackParts(string value)
    {
        const string Prefix = "http://";
        if (!value.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var after = value[Prefix.Length..];
        foreach (var host in LoopbackHosts)
        {
            if (!after.StartsWith(host, StringComparison.Ordinal))
            {
                continue;
            }

            var tail = after[host.Length..];
            int? port = null;
            if (tail.StartsWith(':'))
            {
                var end = tail.IndexOfAny(['/', '?']);
                var digits = end < 0 ? tail[1..] : tail[1..end];
                if (digits.Length is 0 or > 5 || !digits.All(char.IsAsciiDigit))
                {
                    return null;
                }

                port = int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
                tail = end < 0 ? "" : tail[end..];
            }

            if (tail.Length > 0 && tail[0] is not ('/' or '?'))
            {
                return null;
            }

            return (host, port, tail);
        }

        return null;
    }
}
