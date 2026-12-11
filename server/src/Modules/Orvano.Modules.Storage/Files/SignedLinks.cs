using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Files;

/// <summary>
/// Signs and checks file links (spec 0043, AC-11). A signature is the unpadded base64url of
/// <c>IKeyedHash.Compute("storage.signed_url", "v1\n&lt;project&gt;\n&lt;bucket&gt;\n&lt;file&gt;\n&lt;blob&gt;\n&lt;expires&gt;")</c>, every
/// field taken from the stored rows. The blob ID changes on every replace, so a replace voids every earlier link; a
/// delete removes the row; rotating the master key changes the key. Nothing in the database can mint one.
/// Spec 0049 (AC-15): a link for an image transform signs <c>v2</c>, the same fields plus the transform's link text, so
/// it serves only that transform; a link with no transform keeps <c>v1</c>.
/// </summary>
internal static class SignedLinks
{
    public const string Purpose = "storage.signed_url";

    /// <summary>The length of a 32 byte signature as unpadded base64url.</summary>
    public const int SignatureLength = 43;

    /// <summary>The longest <c>expires</c> text: 11 digits reach past the year 5000.</summary>
    public const int MaxExpiresDigits = 11;

    /// <summary>The path of a file's link under <c>/v1</c>: the same path for plain and signed links.</summary>
    public static string PathOf(ProjectId project, string bucket, FileId file) =>
        $"/v1/storage/files/{project}/{bucket}/{file}";

    /// <summary>The signature for one file version until <paramref name="expires"/> (unix seconds).</summary>
    public static string Sign(IKeyedHash hash, ProjectId project, string bucket, FileId file, Guid blobId, long expires, string? transform = null)
    {
        ArgumentNullException.ThrowIfNull(hash);
        return Base64Url.EncodeToString(Compute(hash, project, bucket, file, blobId, expires, transform));
    }

    /// <summary>Whether <paramref name="signature"/> is the signature of that file version and expiry, compared in fixed time.</summary>
    public static bool Verify(IKeyedHash hash, ProjectId project, string bucket, FileId file, Guid blobId, long expires, string signature, string? transform = null)
    {
        ArgumentNullException.ThrowIfNull(hash);
        ArgumentNullException.ThrowIfNull(signature);
        Span<byte> sent = stackalloc byte[32];
        // The status form of the decoder never throws (TryDecodeFromChars throws on a stray character or spare bits that
        // are not zero), and a link must answer 404, never 500. The re-encode check then allows exactly one spelling.
        if (signature.Length != SignatureLength
            || Base64Url.DecodeFromChars(signature, sent, out var consumed, out var written) != OperationStatus.Done
            || consumed != signature.Length || written != sent.Length
            || Base64Url.EncodeToString(sent) != signature)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(sent, Compute(hash, project, bucket, file, blobId, expires, transform));
    }

    /// <summary>
    /// Parses <c>expires</c>: 1 to <see cref="MaxExpiresDigits"/> ASCII digits with no leading zero; anything else is
    /// <see langword="false"/>.
    /// </summary>
    public static bool TryParseExpires(string? text, out long expires)
    {
        expires = 0;
        if (string.IsNullOrEmpty(text) || text.Length > MaxExpiresDigits || text[0] == '0' || !text.All(char.IsAsciiDigit))
        {
            return false;
        }

        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out expires);
    }

    // v1 for the original; v2 adds the transform's link text (spec 0049, AC-15).
    private static byte[] Compute(IKeyedHash hash, ProjectId project, string bucket, FileId file, Guid blobId, long expires, string? transform)
    {
        var message = transform is null
            ? string.Create(CultureInfo.InvariantCulture, $"v1\n{project}\n{bucket}\n{file}\n{blobId:N}\n{expires}")
            : string.Create(CultureInfo.InvariantCulture, $"v2\n{project}\n{bucket}\n{file}\n{blobId:N}\n{expires}\n{transform}");
        return hash.Compute(Purpose, Encoding.UTF8.GetBytes(message));
    }
}
