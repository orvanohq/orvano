using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using MimeKit;

namespace Orvano.Modules.Email.Smtp;

/// <summary>How the connection to the SMTP server is protected (spec 0017, AC-2).</summary>
internal enum SmtpSecurity
{
    /// <summary>No encryption: only for a local relay, and never with credentials.</summary>
    None,

    /// <summary>Plain connect, then STARTTLS, required (usually port 587).</summary>
    StartTls,

    /// <summary>TLS from the first byte (usually port 465).</summary>
    Tls,
}

internal static class SmtpSecurities
{
    public static string ToName(this SmtpSecurity security) => security switch
    {
        SmtpSecurity.None => "none",
        SmtpSecurity.StartTls => "starttls",
        SmtpSecurity.Tls => "tls",
        _ => throw new ArgumentOutOfRangeException(nameof(security)),
    };

    public static bool TryParse(string? name, out SmtpSecurity security)
    {
        switch (name)
        {
            case "none":
                security = SmtpSecurity.None;
                return true;
            case "starttls":
                security = SmtpSecurity.StartTls;
                return true;
            case "tls":
                security = SmtpSecurity.Tls;
                return true;
            default:
                security = default;
                return false;
        }
    }

    public static SmtpSecurity FromName(string name) =>
        TryParse(name, out var security) ? security : throw new InvalidOperationException($"The stored security '{name}' is not one of none, starttls or tls.");
}

/// <summary>
/// The SMTP host rule (spec 0017, AC-2): a DNS name or an IP literal, 1 to 253 characters, with no scheme, path, port or
/// space.
/// </summary>
internal static partial class SmtpHost
{
    public static bool TryCheck(string? text, [NotNullWhen(true)] out string? host, [NotNullWhen(false)] out string? reason)
    {
        host = null;
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length is 0 or > 253)
        {
            reason = "A host is 1 to 253 characters.";
            return false;
        }

        if (IPAddress.TryParse(trimmed, out var address) && (address.AddressFamily == AddressFamily.InterNetworkV6 || trimmed.Count(c => c == '.') == 3))
        {
            host = trimmed;
            reason = null;
            return true;
        }

        if (!DnsName().IsMatch(trimmed))
        {
            reason = "A host is a DNS name such as smtp.example.com or an IP address, with no scheme, path, port or space.";
            return false;
        }

        host = trimmed.ToLowerInvariant();
        reason = null;
        return true;
    }

    [GeneratedRegex(@"^(?=.*[A-Za-z_-])[A-Za-z0-9_](?:[A-Za-z0-9_-]{0,61}[A-Za-z0-9_])?(?:\.[A-Za-z0-9_](?:[A-Za-z0-9_-]{0,61}[A-Za-z0-9_])?)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex DnsName();
}

/// <summary>
/// An email address by spec 0010's email rule (trimmed, 3 to 254 characters, exactly one <c>@</c> with text on both
/// sides, no spaces or control characters), which MimeKit must also read as one plain address.
/// </summary>
internal static class EmailAddressRule
{
    public static bool TryCheck(string? text, [NotNullWhen(true)] out string? address, [NotNullWhen(false)] out string? reason)
    {
        address = null;
        var trimmed = (text ?? "").Trim();
        reason = trimmed.Length is < 3 or > 254 ? "An email is 3 to 254 characters."
            : trimmed.Count(c => c == '@') != 1 || trimmed.StartsWith('@') || trimmed.EndsWith('@') ? "An email has exactly one @ with text on both sides."
            : trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ? "An email has no spaces or control characters."
            : !MailboxAddress.TryParse(trimmed, out var mailbox) || !string.Equals(mailbox.Address, trimmed, StringComparison.Ordinal) ? "This is not an address an email can be sent to."
            : null;
        if (reason is not null)
        {
            return false;
        }

        address = trimmed;
        return true;
    }

    /// <summary>The domain of an address that passed <see cref="TryCheck"/>, for a <c>Message-ID</c>.</summary>
    public static string DomainOf(string address) => address[(address.IndexOf('@', StringComparison.Ordinal) + 1)..];
}

/// <summary>A short text field with no control characters: a username or a sender name.</summary>
internal static class PlainText
{
    public static bool TryCheck(string? text, int maxLength, string what, [NotNullWhen(true)] out string? value, [NotNullWhen(false)] out string? reason)
    {
        value = null;
        var trimmed = (text ?? "").Trim();
        var length = trimmed.EnumerateRunes().Count();
        reason = length == 0 || length > maxLength ? $"{what} is 1 to {maxLength} characters."
            : trimmed.Any(char.IsControl) ? $"{what} has no control characters."
            : null;
        if (reason is not null)
        {
            return false;
        }

        value = trimmed;
        return true;
    }
}
