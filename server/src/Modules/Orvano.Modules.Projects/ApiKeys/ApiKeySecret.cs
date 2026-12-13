using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Orvano.Infrastructure.Redaction;

namespace Orvano.Modules.Projects.ApiKeys;

/// <summary>
/// The secret of a server key (spec 0013, "Tokens and formats"): <c>ork_</c> and 48 characters of lowercase Crockford
/// base32 over 30 random bytes, 240 bits, 52 characters in all. Only its SHA-256 and its last four characters are
/// stored. It never prints itself: <see cref="ToString"/> answers a redacted form, and <see cref="Reveal"/> is the one
/// way to the text, called only to answer the create or the roll that made it.
/// </summary>
internal sealed class ApiKeySecret
{
    [SecretPrefix]
    public const string Prefix = "ork_";
    public const int RandomBytes = 30;
    public const int BodyLength = 48;
    public const int Length = 52;
    public const int HintLength = 4;

    private const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    private readonly string _text;

    private ApiKeySecret(string text) => _text = text;

    /// <summary>SHA-256 over the UTF-8 bytes of the whole secret: what the row holds and the lookup searches by.</summary>
    public byte[] Hash => SHA256.HashData(Encoding.UTF8.GetBytes(_text));

    /// <summary>The last four characters, which the console shows as <c>ork_…hint</c>.</summary>
    public string Hint => _text[^HintLength..];

    /// <summary>A new secret from <see cref="RandomNumberGenerator"/>.</summary>
    public static ApiKeySecret Generate()
    {
        Span<byte> bytes = stackalloc byte[RandomBytes];
        RandomNumberGenerator.Fill(bytes);
        return new ApiKeySecret(Prefix + Encode(bytes));
    }

    /// <summary>
    /// Parses the exact form <c>^ork_[0-9a-hjkmnp-tv-z]{48}$</c>: no trimming, no case folding, and no reading of
    /// <c>i</c>, <c>l</c> or <c>o</c> as digits.
    /// </summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out ApiKeySecret? secret)
    {
        secret = null;
        if (text is null || text.Length != Length || !text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = Prefix.Length; i < text.Length; i++)
        {
            if (!Alphabet.Contains(text[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        secret = new ApiKeySecret(text);
        return true;
    }

    /// <summary>The secret's text. Call it only to put the secret in the one answer that shows it.</summary>
    public string Reveal() => _text;

    /// <summary>Never the secret.</summary>
    public override string ToString() => "ork_[redacted]";

    /// <summary>Crockford base32, five bits per character, most significant first, no padding.</summary>
    internal static string Encode(ReadOnlySpan<byte> bytes)
    {
        var builder = new StringBuilder((bytes.Length * 8 + 4) / 5);
        var buffer = 0;
        var bits = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                builder.Append(Alphabet[(buffer >> bits) & 31]);
            }
        }

        if (bits > 0)
        {
            builder.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return builder.ToString();
    }
}
