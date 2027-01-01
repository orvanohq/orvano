using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Orvano.Modules.Projects.Platforms;

/// <summary>
/// A web origin as a <c>web</c> platform stores it, or as a request's <c>Origin</c> header sends it (spec 0012,
/// "Platform identifiers"). Scheme and host in lowercase, a host outside ASCII in punycode, IPv6 in brackets. On a
/// loopback host a missing port means any port; elsewhere the scheme's own port is dropped and means that port.
/// </summary>
internal sealed record WebOrigin
{
    public const int MaxHostLength = 253;

    private static readonly IdnMapping Idn = new() { AllowUnassigned = false, UseStd3AsciiRules = true };

    private WebOrigin(string scheme, string host, int? port)
    {
        Scheme = scheme;
        Host = host;
        Port = port;
    }

    /// <summary><c>http</c> or <c>https</c>.</summary>
    public string Scheme { get; }

    /// <summary>The host in its normal form: lowercase, punycode, IPv6 in brackets.</summary>
    public string Host { get; }

    /// <summary>The written port, or <see langword="null"/>: any port on a loopback host, the scheme's own elsewhere.</summary>
    public int? Port { get; }

    /// <summary>Whether the host is the machine itself: <c>localhost</c>, a name ending in <c>.localhost</c>, <c>127.0.0.1</c> or <c>[::1]</c>.</summary>
    public bool IsLoopback => IsLoopbackHost(Host);

    /// <summary>The port a request from this origin uses: the written one, or the scheme's own.</summary>
    public int EffectivePort => Port ?? DefaultPort(Scheme);

    /// <summary>The normal form: <c>scheme://host</c> or <c>scheme://host:port</c>.</summary>
    public string Text => Port is { } port ? $"{Scheme}://{Host}:{port.ToString(CultureInfo.InvariantCulture)}" : $"{Scheme}://{Host}";

    /// <summary>Whether a <c>http</c> origin that is not loopback, so its traffic is not encrypted.</summary>
    public bool IsUnencrypted => Scheme == "http" && !IsLoopback;

    /// <summary>Parses a platform identifier or an <c>Origin</c> header. Anything else, including <c>null</c>, fails with a reason.</summary>
    public static bool TryParse(string? raw, [NotNullWhen(true)] out WebOrigin? origin, [NotNullWhen(false)] out string? reason)
    {
        origin = null;
        var text = raw?.Trim() ?? "";
        reason = Check(text);
        if (reason is not null)
        {
            return false;
        }

        var schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        var scheme = text[..schemeEnd].ToLowerInvariant();
        var rest = text[(schemeEnd + 3)..];
        if (rest.EndsWith('/'))
        {
            rest = rest[..^1];
        }

        string hostPart;
        string? portPart = null;
        if (rest.StartsWith('['))
        {
            var close = rest.IndexOf(']', StringComparison.Ordinal);
            if (close < 0)
            {
                reason = "An IPv6 host needs its closing bracket.";
                return false;
            }

            hostPart = rest[..(close + 1)];
            var after = rest[(close + 1)..];
            if (after.Length > 0)
            {
                if (after[0] != ':')
                {
                    reason = "A web origin is a scheme, a host and an optional port, with nothing after them.";
                    return false;
                }

                portPart = after[1..];
            }
        }
        else
        {
            var colon = rest.LastIndexOf(':');
            (hostPart, portPart) = colon < 0 ? (rest, null) : (rest[..colon], rest[(colon + 1)..]);
        }

        if (!TryHost(hostPart, out var host, out reason))
        {
            return false;
        }

        int? port = null;
        if (portPart is not null)
        {
            if (portPart.Length is 0 or > 5 || !portPart.All(char.IsAsciiDigit)
                || !int.TryParse(portPart, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value is < 1 or > 65535)
            {
                reason = "A port is a number from 1 to 65535.";
                return false;
            }

            port = value;
        }

        // On a loopback host a written port is kept, even the scheme's own: it means that port only.
        if (port == DefaultPort(scheme) && !IsLoopbackHost(host))
        {
            port = null;
        }

        origin = new WebOrigin(scheme, host, port);
        return true;
    }

    /// <summary>
    /// Whether a request from <paramref name="requestOrigin"/> may read answers meant for this platform: the scheme and
    /// host are equal, and the port matches (any port for a loopback platform with no port).
    /// </summary>
    public bool Matches(WebOrigin requestOrigin)
    {
        ArgumentNullException.ThrowIfNull(requestOrigin);
        if (requestOrigin.Scheme != Scheme || requestOrigin.Host != Host)
        {
            return false;
        }

        return (IsLoopback && Port is null) || requestOrigin.EffectivePort == EffectivePort;
    }

    public override string ToString() => Text;

    private static string? Check(string text)
    {
        if (text.Length == 0)
        {
            return "A web origin cannot be empty.";
        }

        var schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
        {
            return "A web origin starts with http:// or https://, such as https://app.example.com.";
        }

        var scheme = text[..schemeEnd].ToLowerInvariant();
        if (scheme is not ("http" or "https"))
        {
            return "A web origin's scheme is http or https.";
        }

        var rest = text[(schemeEnd + 3)..];
        if (rest.EndsWith('/'))
        {
            rest = rest[..^1];
        }

        if (rest.Contains('@', StringComparison.Ordinal))
        {
            return "A web origin holds no user name or password.";
        }

        if (rest.Contains('*', StringComparison.Ordinal))
        {
            return "A web origin holds no wildcard (*). Register each address on its own.";
        }

        if (rest.IndexOfAny(['/', '?', '#', '\\']) >= 0)
        {
            return "A web origin has no path, query or fragment: only the scheme, the host and an optional port.";
        }

        return rest.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ? "A web origin holds no spaces or control characters." : null;
    }

    private static bool TryHost(string raw, [NotNullWhen(true)] out string? host, [NotNullWhen(false)] out string? reason)
    {
        host = null;
        reason = null;
        if (raw.Length == 0)
        {
            reason = "A web origin needs a host, such as app.example.com.";
            return false;
        }

        if (raw.StartsWith('['))
        {
            if (!System.Net.IPAddress.TryParse(raw[1..^1], out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                reason = "The host in brackets is not an IPv6 address.";
                return false;
            }

            host = "[" + address.ToString().ToLowerInvariant() + "]";
            return true;
        }

        string ascii;
        try
        {
            ascii = raw.All(char.IsAscii) ? raw.ToLowerInvariant() : Idn.GetAscii(raw).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            reason = "The host is not a valid domain name.";
            return false;
        }

        if (ascii.Length > MaxHostLength)
        {
            reason = $"A host is at most {MaxHostLength} characters.";
            return false;
        }

        var labels = ascii.Split('.');
        if (labels.Any(label => label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' || !label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
        {
            reason = "The host is not a valid domain name or IPv4 address.";
            return false;
        }

        // A browser reads a host whose last label is a number as an IPv4 address and sends it in the dotted form, so
        // another way of writing one would be stored and never match.
        if (IsNumber(labels[^1]) && !(System.Net.IPAddress.TryParse(ascii, out var ipv4) && ipv4.ToString() == ascii))
        {
            reason = "An IPv4 host is four numbers from 0 to 255 joined by dots, with no leading zeros, such as 192.168.1.10.";
            return false;
        }

        host = ascii;
        return true;
    }

    /// <summary>Digits only, or <c>0x</c> and hexadecimal digits, as browsers tell an IPv4 address from a name.</summary>
    private static bool IsNumber(string label) =>
        label.All(char.IsAsciiDigit) || (label.StartsWith("0x", StringComparison.Ordinal) && label.Skip(2).All(char.IsAsciiHexDigit));

    private static bool IsLoopbackHost(string host) =>
        host is "localhost" or "127.0.0.1" or "[::1]" || host.EndsWith(".localhost", StringComparison.Ordinal);

    private static int DefaultPort(string scheme) => scheme == "https" ? 443 : 80;
}
