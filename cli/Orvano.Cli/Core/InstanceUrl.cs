using System.Net;
using System.Text.RegularExpressions;

namespace Orvano.Cli.Core;

/// <summary>Where the instance URL of a run came from (spec 0031, "Instance URL resolution").</summary>
internal enum UrlSource
{
    Flag,
    Environment,
    LinkFile,
    Default,
}

/// <summary>The instance a command talks to, in its normal form <c>scheme://host[:port]</c>.</summary>
internal sealed record Instance(string Url, UrlSource Source);

/// <summary>The normal form of an instance address, and the HTTPS rule (AC-11).</summary>
internal static partial class InstanceUrl
{
    /// <summary>
    /// <paramref name="raw"/> as <c>scheme://host[:port]</c>: lowercase host, default port dropped, a lone <c>/</c>
    /// path dropped. Refuses anything else with <c>cli.url_invalid</c>, and plain HTTP off loopback with
    /// <c>cli.https_required</c>.
    /// </summary>
    public static string Normalize(string raw)
    {
        var text = raw.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.UserInfo.Length > 0
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0
            || uri.AbsolutePath != "/"
            || uri.Host.Length == 0)
        {
            throw CliErrors.UrlInvalid(text);
        }

        var host = uri.Host.ToLowerInvariant();
        if (uri.Scheme == Uri.UriSchemeHttp && !IsLoopback(host))
        {
            throw CliErrors.HttpsRequired(text);
        }

        var hostPart = uri.HostNameType == UriHostNameType.IPv6 && !host.StartsWith('[') ? $"[{host}]" : host;
        return uri.IsDefaultPort ? $"{uri.Scheme}://{hostPart}" : $"{uri.Scheme}://{hostPart}:{uri.Port}";
    }

    /// <summary>The origin of any URL in the same normal form, or <see langword="null"/> when it is not one.</summary>
    public static string? OriginOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        var host = uri.Host.ToLowerInvariant();
        var hostPart = uri.HostNameType == UriHostNameType.IPv6 && !host.StartsWith('[') ? $"[{host}]" : host;
        return uri.IsDefaultPort ? $"{uri.Scheme}://{hostPart}" : $"{uri.Scheme}://{hostPart}:{uri.Port}";
    }

    /// <summary><c>localhost</c>, <c>*.localhost</c>, <c>127.0.0.1</c> and <c>::1</c>: plain HTTP is allowed there.</summary>
    public static bool IsLoopback(string host)
    {
        var bare = host.Trim('[', ']');
        return bare == "localhost"
            || bare.EndsWith(".localhost", StringComparison.Ordinal)
            || (IPAddress.TryParse(bare, out var address) && (address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback)));
    }

    /// <summary>
    /// A token the CLI sends (AC-12; spec 0033, AC-23): a CLI login (<c>orl_</c>) or an agent token (<c>ora_</c>),
    /// each followed by 48 lowercase Crockford base32 characters.
    /// </summary>
    public static bool IsCliToken(string token) => CliTokenShape().IsMatch(token);

    /// <summary>An agent token as issued: <c>ora_</c> and 48 lowercase Crockford base32 characters (spec 0033).</summary>
    public static bool IsAgentToken(string token) => IsCliToken(token) && token.StartsWith("ora_", StringComparison.Ordinal);

    [GeneratedRegex("^(orl|ora)_[0-9a-hjkmnp-tv-z]{48}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex CliTokenShape();
}
