using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Orvano.Wire.Api;

namespace Orvano.Modules.Storage.Uploads;

/// <summary>
/// Reads and writes the tus 1.0.0 headers (spec 0045, AC-3 and AC-7): <c>Upload-Length</c> and <c>Upload-Offset</c>
/// (1 to 19 digits, no sign, no leading zero, within a 64 bit integer), <c>Upload-Metadata</c> (comma separated
/// <c>key base64value</c> pairs) and <c>Upload-Expires</c> (an RFC 9110 date). Pure functions, so unit tests cover them.
/// </summary>
internal static class TusHeaders
{
    /// <summary>The media type of a chunk's body.</summary>
    public const string ChunkMediaType = "application/offset+octet-stream";

    /// <summary>The largest <c>Upload-Metadata</c> header, in bytes of its text.</summary>
    public const int MaxMetadataLength = 32 * 1024;

    private const int MaxKeyLength = 64;

    /// <summary>Whether the request sent exactly <c>Tus-Resumable: 1.0.0</c>.</summary>
    public static bool HasVersion(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var values = request.Headers[ApiHeaders.TusResumable];
        return values.Count == 1 && string.Equals(values[0]?.Trim(), ApiHeaders.TusProtocolVersion, StringComparison.Ordinal);
    }

    /// <summary>Parses one <c>Upload-Length</c> or <c>Upload-Offset</c> value; false for anything but plain digits within a <see cref="long"/>.</summary>
    public static bool TryParseSize(StringValues values, out long size)
    {
        size = 0;
        if (values.Count != 1 || values[0] is not { } text)
        {
            return false;
        }

        text = text.Trim();
        if (text.Length is 0 or > 19 || (text.Length > 1 && text[0] == '0') || !text.All(char.IsAsciiDigit))
        {
            return false;
        }

        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out size);
    }

    /// <summary>
    /// Parses <c>Upload-Metadata</c>: comma separated pairs of a key (<c>^[A-Za-z0-9_.-]{1,64}$</c>) and an optional
    /// standard base64 value of UTF-8 text, no key twice, at most 32 KiB in all, one header line. An absent header is an
    /// empty map; a key with no value is an empty string. Answers the reason on failure.
    /// </summary>
    public static bool TryParseMetadata(StringValues values, out IReadOnlyDictionary<string, string> metadata, out string? reason)
    {
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        metadata = pairs;
        reason = null;
        if (values.Count == 0)
        {
            return true;
        }

        if (values.Count > 1)
        {
            reason = "Send Upload-Metadata once, as one header line.";
            return false;
        }

        var text = values[0] ?? "";
        if (text.Length > MaxMetadataLength)
        {
            reason = $"Upload-Metadata is at most {MaxMetadataLength} bytes.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        foreach (var raw in text.Split(','))
        {
            var pair = raw.Trim();
            var space = pair.IndexOf(' ', StringComparison.Ordinal);
            var key = space < 0 ? pair : pair[..space];
            var encoded = space < 0 ? "" : pair[(space + 1)..].Trim();
            if (!IsKey(key))
            {
                reason = "An Upload-Metadata key is 1 to 64 letters, digits, _, . or -.";
                return false;
            }

            if (pairs.ContainsKey(key))
            {
                reason = $"The Upload-Metadata key '{key}' appears twice.";
                return false;
            }

            string value;
            try
            {
                value = strict.GetString(Convert.FromBase64String(encoded));
            }
            catch (Exception exception) when (exception is FormatException or DecoderFallbackException)
            {
                reason = $"The Upload-Metadata value of '{key}' is not standard base64 of UTF-8 text.";
                return false;
            }

            pairs[key] = value;
        }

        return true;
    }

    /// <summary>The first of the keys that is present, else null.</summary>
    public static string? First(IReadOnlyDictionary<string, string> metadata, params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        foreach (var key in keys)
        {
            if (metadata.TryGetValue(key, out var value))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>An <c>Upload-Expires</c> value: an RFC 9110 date in GMT.</summary>
    public static string Expires(DateTimeOffset at) => at.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture);

    /// <summary>A size as header text.</summary>
    public static string Size(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Whether the request's <c>Content-Type</c> is the chunk media type (parameters ignored).</summary>
    public static bool IsChunk(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var type = request.ContentType;
        if (type is null)
        {
            return false;
        }

        var media = type.Split(';')[0].Trim();
        return media.Equals(ChunkMediaType, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether the request carries a body: a <c>Content-Length</c> above 0 or any <c>Transfer-Encoding</c>.</summary>
    public static bool HasBody(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.ContentLength > 0 || request.Headers.TransferEncoding.Count > 0;
    }

    private static bool IsKey(string key) =>
        key.Length is > 0 and <= MaxKeyLength && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');
}
