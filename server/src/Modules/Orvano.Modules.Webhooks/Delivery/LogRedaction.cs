using System.Text;
using System.Text.RegularExpressions;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>
/// What the delivery log hides (spec 0058, AC-6): every signature, the endpoint's secrets, and the receiver's
/// credentials and cookies. The log never holds a secret or a signature someone could replay.
/// </summary>
internal static partial class LogRedaction
{
    /// <summary>What a hidden value is shown as.</summary>
    public const string Redacted = "[redacted]";

    /// <summary>The most response headers kept.</summary>
    public const int MaxHeaders = 50;

    /// <summary>The most bytes of response header names and values kept, together.</summary>
    public const int MaxHeaderBytes = 8 * 1024;

    /// <summary>The most bytes of the response body kept.</summary>
    public const int MaxBodyBytes = 4096;

    /// <summary>Response headers whose values are always hidden.</summary>
    private static readonly HashSet<string> HiddenHeaders = new(StringComparer.Ordinal)
    {
        "set-cookie", "set-cookie2", "authorization", "proxy-authorization", "proxy-authenticate", "www-authenticate",
    };

    /// <summary>The request's <c>webhook-signature</c> as the log shows it: each signature <c>v1,[redacted]</c>.</summary>
    public static string Signature(string header)
    {
        ArgumentNullException.ThrowIfNull(header);
        return string.Join(' ', header.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(s => s.StartsWith("v1,", StringComparison.Ordinal) ? "v1," + Redacted : Redacted));
    }

    /// <summary>Text from the receiver with every signature shaped run and every given secret replaced.</summary>
    public static string Scrub(string text, IReadOnlyList<string> secrets)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(secrets);
        var scrubbed = SignatureRun().Replace(text, Redacted);
        foreach (var secret in secrets)
        {
            if (secret.Length > 0)
            {
                scrubbed = scrubbed.Replace(secret, Redacted, StringComparison.Ordinal);
            }
        }

        return scrubbed;
    }

    /// <summary>
    /// The response headers the log keeps: in order, names lower case, at most <see cref="MaxHeaders"/> and
    /// <see cref="MaxHeaderBytes"/>, credentials and cookies hidden, every value scrubbed.
    /// </summary>
    public static IReadOnlyList<HeaderEntry> Headers(IEnumerable<(string Name, string Value)> headers, IReadOnlyList<string> secrets)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var kept = new List<HeaderEntry>();
        var bytes = 0;
        foreach (var (rawName, rawValue) in headers)
        {
            var name = rawName.ToLowerInvariant();
            var value = HiddenHeaders.Contains(name) ? Redacted : Scrub(Text(rawValue), secrets);
            var size = Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(value);
            if (kept.Count == MaxHeaders || bytes + size > MaxHeaderBytes)
            {
                break;
            }

            kept.Add(new HeaderEntry(name, value));
            bytes += size;
        }

        return kept;
    }

    /// <summary>
    /// The first <see cref="MaxBodyBytes"/> of a body as text: invalid UTF-8 and NUL become U+FFFD (Postgres
    /// <c>text</c> refuses NUL), then scrubbed.
    /// </summary>
    public static string Body(ReadOnlySpan<byte> bytes, IReadOnlyList<string> secrets)
    {
        var length = Math.Min(bytes.Length, MaxBodyBytes);
        var decoded = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false).GetString(bytes[..length]);
        return Scrub(Text(decoded), secrets);
    }

    private static string Text(string value) => value.Replace('\0', '�');

    [GeneratedRegex("v1,[A-Za-z0-9+/]{43}=", RegexOptions.CultureInvariant)]
    private static partial Regex SignatureRun();
}
