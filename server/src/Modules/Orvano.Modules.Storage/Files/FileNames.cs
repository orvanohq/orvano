using System.Text;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Storage.Files;

/// <summary>
/// The file name rules of spec 0041 (AC-10) and the download file names of AC-11. A name is text for people and the
/// <c>prefix</c> filter; it never builds a path on disk.
/// </summary>
internal static class FileNames
{
    /// <summary>The longest name in UTF-8 bytes.</summary>
    public const int MaxBytes = 1024;

    /// <summary>The name after NFC, or the reason it is refused (field <paramref name="field"/>).</summary>
    public static FieldError? Check(string? name, string field, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrEmpty(name))
        {
            return new FieldError("body", field, "required", "A file needs a name: send a name part or a filename on the file part.");
        }

        string nfc;
        try
        {
            nfc = name.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return Invalid(field, "A file name must be valid Unicode text.");
        }

        var bytes = Encoding.UTF8.GetByteCount(nfc);
        if (bytes is < 1 or > MaxBytes)
        {
            return new FieldError("body", field, "too_long", $"A file name is 1 to {MaxBytes} bytes of UTF-8.");
        }

        foreach (var c in nfc)
        {
            if (c <= '\u001F' || (c >= '\u007F' && c <= '\u009F'))
            {
                return Invalid(field, "A file name cannot hold control characters.");
            }

            if (c == '\\')
            {
                return Invalid(field, @"A file name cannot hold \; use / to separate folders.");
            }
        }

        if (nfc[0] == '/' || nfc[^1] == '/')
        {
            return Invalid(field, "A file name cannot start or end with /.");
        }

        foreach (var segment in nfc.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return Invalid(field, "A file name cannot hold an empty, . or .. segment.");
            }
        }

        normalized = nfc;
        return null;
    }

    /// <summary>Whether a <c>prefix</c> filter is short enough (AC-12).</summary>
    public static bool IsPrefixAllowed(string prefix) => Encoding.UTF8.GetByteCount(prefix) <= MaxBytes;

    /// <summary>The last <c>/</c> segment of a stored name.</summary>
    public static string LastSegment(string name)
    {
        var slash = name.LastIndexOf('/');
        return slash < 0 ? name : name[(slash + 1)..];
    }

    /// <summary>The <c>Content-Disposition</c> value of AC-11: <c>attachment</c>, an ASCII <c>filename</c> and an RFC 5987 <c>filename*</c>.</summary>
    public static string ContentDisposition(string name)
    {
        var segment = LastSegment(name);
        var ascii = new StringBuilder(segment.Length);
        foreach (var rune in segment.EnumerateRunes())
        {
            var value = rune.Value;
            ascii.Append(value is >= 0x20 and <= 0x7E && value is not ('"' or '\\' or ';' or '%') ? (char)value : '_');
        }

        var plain = ascii.Length == 0 ? "download" : ascii.ToString();
        return $"attachment; filename=\"{plain}\"; filename*=UTF-8''{Rfc5987(segment)}";
    }

    private static string Rfc5987(string value)
    {
        var builder = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            if (char.IsAsciiLetterOrDigit(c) || c is '!' or '#' or '$' or '&' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~')
            {
                builder.Append(c);
            }
            else
            {
                builder.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    private static FieldError Invalid(string field, string reason) => new("body", field, "invalid_format", reason);
}
