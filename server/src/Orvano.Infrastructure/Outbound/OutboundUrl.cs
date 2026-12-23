using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Orvano.Infrastructure.Outbound;

/// <summary>Why a URL cannot take outbound requests.</summary>
public enum OutboundUrlProblem
{
    /// <summary>The URL is fine.</summary>
    None,

    /// <summary>Not an absolute URL of an allowed scheme and shape (spec 0057, AC-6).</summary>
    Invalid,

    /// <summary>Its host is an address or a name the outbound rule refuses (spec 0057, AC-7).</summary>
    NotAllowed,
}

/// <summary>A checked outbound URL, or why it was refused.</summary>
/// <param name="Problem">The verdict.</param>
/// <param name="Url">The parsed URL when <paramref name="Problem"/> is <see cref="OutboundUrlProblem.None"/>.</param>
/// <param name="Reason">What is wrong, for a person; never echoes more than the host.</param>
public sealed record OutboundUrlCheck(OutboundUrlProblem Problem, Uri? Url, string? Reason)
{
    internal static OutboundUrlCheck Bad(string reason) => new(OutboundUrlProblem.Invalid, null, reason);

    internal static OutboundUrlCheck Refused(string reason) => new(OutboundUrlProblem.NotAllowed, null, reason);
}

/// <summary>
/// The shape and early host checks for a URL a tenant gives Orvano to call (spec 0057, AC-6, AC-7). These checks give a
/// clear answer when the URL is saved; the wall is <see cref="GuardedConnector"/>, which checks the address at connect
/// time whatever the URL looked like.
/// </summary>
public static class OutboundUrl
{
    /// <summary>The longest URL accepted.</summary>
    public const int MaxLength = 2048;

    private static readonly string[] LocalSuffixes = [".localhost", ".local", ".internal", ".home.arpa", ".localdomain"];

    /// <summary>Checks <paramref name="text"/>. <paramref name="allowHttp"/> also accepts <c>http</c>; <paramref name="own"/> are the server's own addresses, refused too.</summary>
    public static OutboundUrlCheck Check(string? text, bool allowHttp, OutboundAddressRule rule, IReadOnlySet<IPAddress>? own = null)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (string.IsNullOrWhiteSpace(text))
        {
            return OutboundUrlCheck.Bad("Give an absolute https:// URL.");
        }

        if (text.Length > MaxLength)
        {
            return OutboundUrlCheck.Bad($"The URL is longer than {MaxLength} characters.");
        }

        if (text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            return OutboundUrlCheck.Bad("The URL holds spaces or control characters.");
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var url))
        {
            return OutboundUrlCheck.Bad("That is not an absolute URL.");
        }

        var schemeAllowed = url.Scheme == Uri.UriSchemeHttps || (allowHttp && url.Scheme == Uri.UriSchemeHttp);
        if (!schemeAllowed)
        {
            return OutboundUrlCheck.Bad(allowHttp ? "Use an https:// or http:// URL." : "Use an https:// URL.");
        }

        if (!string.IsNullOrEmpty(url.UserInfo) || text.AsSpan(url.Scheme.Length + 3).IndexOf('@') is var at && at >= 0 && at < HostEnd(text, url))
        {
            return OutboundUrlCheck.Bad("Leave the user name and password out of the URL.");
        }

        if (text.Contains('#', StringComparison.Ordinal))
        {
            return OutboundUrlCheck.Bad("Leave the fragment (#...) out of the URL.");
        }

        if (string.IsNullOrEmpty(url.Host))
        {
            return OutboundUrlCheck.Bad("The URL has no host.");
        }

        switch (url.HostNameType)
        {
            case UriHostNameType.IPv4:
            case UriHostNameType.IPv6:
                var authority = text.AsSpan(url.Scheme.Length + 3, HostEnd(text, url));
                if (url.HostNameType == UriHostNameType.IPv6 && (url.Host.Contains('%', StringComparison.Ordinal) || authority.Contains('%')))
                {
                    return OutboundUrlCheck.Bad("Leave the zone ID (%...) out of an IPv6 address.");
                }

                var address = IPAddress.Parse(url.Host.Trim('[', ']'));
                if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
                {
                    return OutboundUrlCheck.Bad("Leave the zone ID (%...) out of an IPv6 address.");
                }

                return rule.IsAllowed(address, own)
                    ? new OutboundUrlCheck(OutboundUrlProblem.None, url, null)
                    : OutboundUrlCheck.Refused($"The address {url.Host} is private, loopback, link local, reserved or this server's own.");
            case UriHostNameType.Dns:
                return CheckName(url, rule);
            default:
                return OutboundUrlCheck.Bad("The URL's host is not a DNS name or an IP address.");
        }
    }

    // A DNS host: at least two labels, letters digits and hyphens after IDN, a last label that is no number, and none of
    // the local names unless loopback is allowed.
    private static OutboundUrlCheck CheckName(Uri url, OutboundAddressRule rule)
    {
        string ascii;
        try
        {
            ascii = url.IdnHost.ToLowerInvariant();
        }
        catch (UriFormatException)
        {
            return OutboundUrlCheck.Bad("The URL's host name is not valid.");
        }

        var name = ascii.EndsWith('.') ? ascii[..^1] : ascii;
        if (name == "localhost" || name == "localdomain" || LocalSuffixes.Any(s => name.EndsWith(s, StringComparison.Ordinal)))
        {
            // Only an operator who allows loopback may name this machine or the local network.
            return rule.IsAllowed(IPAddress.Loopback)
                ? new OutboundUrlCheck(OutboundUrlProblem.None, url, null)
                : OutboundUrlCheck.Refused($"The host {name} names this machine or a local network.");
        }

        var labels = name.Split('.');
        if (labels.Length < 2 || labels.Any(l => l.Length is 0 or > 63 || !l.All(IsLdh) || l[0] == '-' || l[^1] == '-'))
        {
            return OutboundUrlCheck.Bad("Use a full host name such as hooks.example.com.");
        }

        var last = labels[^1];
        if (last.All(char.IsAsciiDigit) || (last.StartsWith("0x", StringComparison.Ordinal) && last.Length > 2 && last[2..].All(char.IsAsciiHexDigit)))
        {
            return OutboundUrlCheck.Bad("The host looks like a number; write an IP address in its usual dotted form, or use a host name.");
        }

        return new OutboundUrlCheck(OutboundUrlProblem.None, url, null);
    }

    private static bool IsLdh(char c) => char.IsAsciiLetterOrDigit(c) || c == '-';

    // Where the authority ends in the raw text, so an @ in the path or query is not taken for user info.
    private static int HostEnd(string text, Uri url)
    {
        var start = url.Scheme.Length + 3;
        var rest = text.AsSpan(start);
        var end = rest.IndexOfAny('/', '?', '#');
        return end < 0 ? rest.Length : end;
    }

    /// <summary>The host of a URL for a log line: never the path or query.</summary>
    public static string HostOf(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return url.IsDefaultPort ? url.IdnHost : string.Create(CultureInfo.InvariantCulture, $"{url.IdnHost}:{url.Port}");
    }
}
