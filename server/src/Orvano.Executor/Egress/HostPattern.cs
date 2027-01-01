using System.Globalization;
using System.Text.RegularExpressions;

namespace Orvano.Executor.Egress;

/// <summary>
/// One egress allowlist entry (spec 0053, AC-7): an exact host name, <c>*.example.com</c> (any name under it, not the
/// name itself) or <c>*</c> (any host). Hosts are compared after <see cref="EgressHost.Normalize"/>.
/// </summary>
internal static partial class HostPattern
{
    public static bool IsValid(string? pattern) =>
        pattern == "*"
        || (pattern is not null && pattern.StartsWith("*.", StringComparison.Ordinal) && EgressHost.IsHostName(pattern[2..]))
        || EgressHost.IsHostName(pattern);

    /// <summary>Whether <paramref name="host"/> (normalized) matches any pattern.</summary>
    public static bool Matches(IEnumerable<string> patterns, string host)
    {
        foreach (var pattern in patterns)
        {
            if (pattern == "*" || pattern == host)
            {
                return true;
            }

            if (pattern.StartsWith("*.", StringComparison.Ordinal) && host.EndsWith(pattern[1..], StringComparison.Ordinal)
                && host.Length > pattern.Length - 1)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>The host rules the egress proxy applies before any check (spec 0053, AC-7).</summary>
internal static partial class EgressHost
{
    private static readonly IdnMapping Idn = new() { AllowUnassigned = false, UseStd3AsciiRules = true };

    /// <summary>
    /// Lowercases, drops one trailing dot and turns a non ASCII name into punycode. Answers null for anything that is
    /// neither a host name nor an accepted IP literal, and sets <paramref name="numeric"/> when the text looks like an
    /// IP address in a form the proxy refuses (<c>2130706433</c>, <c>0x7f.1</c>, <c>0177.0.0.1</c>).
    /// </summary>
    public static string? Normalize(string raw, out bool numeric)
    {
        numeric = false;
        if (string.IsNullOrEmpty(raw) || raw.Length > 255)
        {
            return null;
        }

        if (raw[0] == '[')
        {
            if (raw[^1] != ']' || !System.Net.IPAddress.TryParse(raw.AsSpan(1, raw.Length - 2), out var v6)
                || v6.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6 || raw.Contains('%'))
            {
                return null;
            }

            return "[" + v6 + "]";
        }

        var host = raw.ToLowerInvariant();
        if (host.EndsWith('.'))
        {
            host = host[..^1];
        }

        if (host.Any(c => c > 0x7f))
        {
            try
            {
                host = Idn.GetAscii(host);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        var lastLabel = host[(host.LastIndexOf('.') + 1)..];
        if (lastLabel.Length > 0 && (lastLabel.All(char.IsAsciiDigit) || lastLabel.StartsWith("0x", StringComparison.Ordinal)))
        {
            if (IsCanonicalIPv4(host))
            {
                return host;
            }

            numeric = true;
            return null;
        }

        return IsHostName(host) ? host : null;
    }

    /// <summary>Whether <paramref name="host"/> is an IP literal (a dotted quad or a bracketed IPv6 address).</summary>
    public static bool IsLiteral(string host) => host.StartsWith('[') || IsCanonicalIPv4(host);

    public static bool IsHostName(string? host) => host is { Length: > 0 and <= 253 } && HostName().IsMatch(host) && !IsCanonicalIPv4(host);

    /// <summary>Four decimal parts from 0 to 255 with no leading zeros.</summary>
    public static bool IsCanonicalIPv4(string host) => DottedQuad().IsMatch(host);

    [GeneratedRegex("^(?=.{1,253}\\z)[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?(\\.[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostName();

    [GeneratedRegex("^(25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])(\\.(25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])){3}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DottedQuad();
}
