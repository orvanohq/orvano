using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;

namespace Orvano.Modules.Sites.Domains;

/// <summary>
/// The custom domain name rules (spec 0083, AC-1): the ASCII form of a host name, checked label by label, and the names a
/// tenant may never hold because the instance itself answers on them.
/// </summary>
internal static class DomainNames
{
    /// <summary>The longest name DNS carries.</summary>
    public const int MaxLength = 253;

    /// <summary>The longest name a project may add: its TXT record's name, <c>_orvano-challenge.</c> in front of it, must fit DNS too.</summary>
    public static readonly int MaxAddedLength = MaxLength - DomainTokens.RecordPrefix.Length;

    // The special use last labels a public name never ends in (RFC 6761, 6762, 7686, 8375, 9476 and friends). Only the
    // last label is checked: example.com is a valid name, shop.example is not; home.arpa is covered by arpa.
    private static readonly HashSet<string> SpecialUse = new(StringComparer.Ordinal)
    {
        "localhost", "local", "internal", "test", "example", "invalid", "onion", "arpa", "alt",
    };

    private static readonly IdnMapping Idn = new() { AllowUnassigned = false, UseStd3AsciiRules = true };

    /// <summary>
    /// Normalizes <paramref name="value"/> into its lowercase ASCII form, or says which rule it breaks. With
    /// <paramref name="allowLocalNames"/> a special use last label is allowed (test hosts and the AppHost).
    /// </summary>
    public static bool TryNormalize(string? value, bool allowLocalNames, [NotNullWhen(true)] out string? name, [NotNullWhen(false)] out string? reason)
    {
        name = null;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024)
        {
            reason = "domain must be a host name such as shop.example.com.";
            return false;
        }

        var text = value.Trim();
        if (text.EndsWith('.'))
        {
            text = text[..^1];
        }

        if (text.Contains('*', StringComparison.Ordinal))
        {
            reason = "domain must not be a wildcard; add each name on its own.";
            return false;
        }

        if (IPAddress.TryParse(text.Trim('[', ']'), out _))
        {
            reason = "domain must be a host name, not an IP address.";
            return false;
        }

        string ascii;
        try
        {
            ascii = Idn.GetAscii(text).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            reason = "domain must be a host name of letters, digits and hyphens (Unicode names are turned into their xn-- form).";
            return false;
        }

        if (ascii.Length > MaxLength)
        {
            reason = $"domain must be at most {MaxLength} characters in its ASCII form.";
            return false;
        }

        var labels = ascii.Split('.');
        if (labels.Length < 2)
        {
            reason = "domain must have at least two labels, such as example.com.";
            return false;
        }

        foreach (var label in labels)
        {
            if (!IsLabel(label))
            {
                reason = "each label of domain is 1 to 63 letters, digits or hyphens, not starting or ending with a hyphen.";
                return false;
            }
        }

        var last = labels[^1];
        if (last.All(char.IsAsciiDigit))
        {
            reason = "the last label of domain must not be all digits.";
            return false;
        }

        if (!allowLocalNames && SpecialUse.Contains(last))
        {
            reason = $"domain must be a public name; .{last} is a special use name that no public certificate covers.";
            return false;
        }

        name = ascii;
        reason = null;
        return true;
    }

    /// <summary>
    /// Whether <paramref name="name"/> is one the instance answers on itself (AC-1, AC-8): the host of <c>Api:PublicUrl</c>,
    /// the console's own host (spec 0105), the sites host or a name under it, or the routing target.
    /// </summary>
    public static bool IsReserved(string name, InstanceHosts hosts) =>
        (hosts.Api is { } api && name == api)
        || (hosts.Console is { } console && name == console)
        || (hosts.Sites is { } sites && (name == sites || name.EndsWith("." + sites, StringComparison.Ordinal)))
        || (hosts.RoutingTarget is { } target && name == target);

    /// <summary>
    /// The ASCII host of a request's <c>Host</c> header (port and a trailing dot dropped, lowercase), or null for an empty,
    /// bracketed (IPv6) or non ASCII header. Never <c>X-Forwarded-Host</c>.
    /// </summary>
    public static string? HostOf(string? hostHeader)
    {
        if (string.IsNullOrEmpty(hostHeader) || hostHeader.Length > 300 || hostHeader.StartsWith('['))
        {
            return null;
        }

        var host = hostHeader;
        var colon = host.LastIndexOf(':');
        if (colon >= 0)
        {
            host = host[..colon];
        }

        host = host.TrimEnd('.');
        foreach (var c in host)
        {
            if (c > 127)
            {
                return null;
            }
        }

        return host.Length == 0 ? null : host.ToLowerInvariant();
    }

    private static bool IsLabel(string label)
    {
        if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
        {
            return false;
        }

        foreach (var c in label)
        {
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-')
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>The hosts the instance answers on itself, lowercase ASCII, each null when not set (spec 0083, AC-1).</summary>
/// <param name="Api">The host of <c>Api:PublicUrl</c>.</param>
/// <param name="Console">The host of <c>Api:ConsoleUrl</c> (spec 0105).</param>
/// <param name="Sites">The host of <c>Sites:BaseUrl</c>.</param>
/// <param name="RoutingTarget">The routing <c>CNAME</c> target: <c>Sites:Domains:RoutingTarget</c>, else the API host.</param>
internal sealed record InstanceHosts(string? Api, string? Console, string? Sites, string? RoutingTarget);
