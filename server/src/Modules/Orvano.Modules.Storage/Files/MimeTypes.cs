using System.Text.RegularExpressions;

namespace Orvano.Modules.Storage.Files;

/// <summary>The type grammar of spec 0041 ("MIME rules"): declared types, allow list entries and the allow list match.</summary>
internal static partial class MimeTypes
{
    public const string OctetStream = "application/octet-stream";

    [GeneratedRegex("^[a-z0-9][a-z0-9!#$&^_.+-]{0,126}/[a-z0-9][a-z0-9!#$&^_.+-]{0,126}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TypePattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9!#$&^_.+-]{0,126}/\\*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex WildcardPattern();

    /// <summary>Whether <paramref name="type"/> is a well formed lowercase <c>type/subtype</c>.</summary>
    public static bool IsWellFormed(string? type) => type is not null && TypePattern().IsMatch(type);

    /// <summary>Whether <paramref name="entry"/> may stand in <c>allowed_mime_types</c>: a type or <c>type/*</c>.</summary>
    public static bool IsAllowListEntry(string entry) => IsWellFormed(entry) || WildcardPattern().IsMatch(entry);

    /// <summary>
    /// The declared type from a part's <c>Content-Type</c>: lowercased, parameters dropped, or <see langword="null"/>
    /// when what is left is not well formed.
    /// </summary>
    public static string? Declared(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return null;
        }

        var semicolon = contentType.IndexOf(';', StringComparison.Ordinal);
        var bare = (semicolon < 0 ? contentType : contentType[..semicolon]).Trim().ToLowerInvariant();
        return IsWellFormed(bare) ? bare : null;
    }

    /// <summary>Whether a stored type passes a bucket's allow list (an empty list allows every type).</summary>
    public static bool IsAllowed(string type, IReadOnlyList<string> allowList)
    {
        if (allowList.Count == 0)
        {
            return true;
        }

        var slash = type.IndexOf('/', StringComparison.Ordinal);
        var family = slash < 0 ? type : type[..slash];
        foreach (var entry in allowList)
        {
            if (string.Equals(entry, type, StringComparison.Ordinal))
            {
                return true;
            }

            if (entry.EndsWith("/*", StringComparison.Ordinal) && string.Equals(entry[..^2], family, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The stored type (AC-9): an exact signature wins, a container keeps a compatible declared type, then the declared type, then octet stream.</summary>
    public static string Decide(ReadOnlySpan<byte> head, string? declared)
    {
        var sniff = MimeSniffer.Sniff(head);
        if (sniff is { } found)
        {
            if (found.Container && declared is not null && found.Keeps(declared))
            {
                return declared;
            }

            return found.Type;
        }

        return declared ?? OctetStream;
    }
}

/// <summary>
/// The signature table of spec 0041 ("MIME rules"), read from a file's first bytes. Weak signatures and text formats
/// are left out on purpose: the download headers make HTML and SVG harmless anyway.
/// </summary>
internal static class MimeSniffer
{
    /// <summary>How many leading bytes the sniffer reads.</summary>
    public const int HeadLength = 512;

    /// <summary>What a signature found: the type, and for a container the declared families it keeps.</summary>
    internal sealed record Sniffed(string Type, bool Container, string[] KeptFamilies, string[] KeptTypes)
    {
        public bool Keeps(string declared)
        {
            if (KeptTypes.Contains(declared, StringComparer.Ordinal))
            {
                return true;
            }

            var slash = declared.IndexOf('/', StringComparison.Ordinal);
            return slash > 0 && KeptFamilies.Contains(declared[..slash], StringComparer.Ordinal);
        }
    }

    private static Sniffed Exact(string type) => new(type, false, [], []);

    public static Sniffed? Sniff(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return Exact("image/png");
        }

        if (head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
        {
            return Exact("image/jpeg");
        }

        if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8))
        {
            return Exact("image/gif");
        }

        if (head.StartsWith("RIFF"u8) && head.Length >= 12)
        {
            var form = head.Slice(8, 4);
            if (form.SequenceEqual("WEBP"u8))
            {
                return Exact("image/webp");
            }

            if (form.SequenceEqual("WAVE"u8))
            {
                return Exact("audio/wav");
            }

            if (form.SequenceEqual("AVI "u8))
            {
                return Exact("video/x-msvideo");
            }
        }

        if (head.StartsWith("II*\0"u8) || head.StartsWith("MM\0*"u8))
        {
            return Exact("image/tiff");
        }

        if (head.StartsWith("%PDF-"u8))
        {
            return Exact("application/pdf");
        }

        if (head.StartsWith((ReadOnlySpan<byte>)[0x1F, 0x8B, 0x08]))
        {
            return Exact("application/gzip");
        }

        if (head.StartsWith((ReadOnlySpan<byte>)[0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]))
        {
            return Exact("application/x-7z-compressed");
        }

        if (head.StartsWith((ReadOnlySpan<byte>)[0x52, 0x61, 0x72, 0x21, 0x1A, 0x07]))
        {
            return Exact("application/vnd.rar");
        }

        if (head.StartsWith((ReadOnlySpan<byte>)[0x00, 0x61, 0x73, 0x6D]))
        {
            return Exact("application/wasm");
        }

        if (head.StartsWith("ID3"u8))
        {
            return Exact("audio/mpeg");
        }

        if (head.StartsWith("fLaC"u8))
        {
            return Exact("audio/flac");
        }

        if (head.StartsWith((ReadOnlySpan<byte>)[0x50, 0x4B, 0x03, 0x04]))
        {
            return new Sniffed("application/zip", true, ["application"], []);
        }

        if (head.Length >= 12 && head.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = head.Slice(8, 4);
            var type = brand.SequenceEqual("avif"u8) ? "image/avif"
                : brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8) || brand.SequenceEqual("mif1"u8) ? "image/heic"
                : brand.SequenceEqual("qt  "u8) ? "video/quicktime"
                : brand.SequenceEqual("M4A "u8) ? "audio/mp4"
                : "video/mp4";
            return new Sniffed(type, true, ["video", "audio", "image"], []);
        }

        if (head.StartsWith("OggS"u8))
        {
            return new Sniffed("application/ogg", true, ["audio", "video"], ["application/ogg"]);
        }

        if (head.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3]))
        {
            return new Sniffed("video/webm", true, ["video", "audio"], []);
        }

        return null;
    }
}
