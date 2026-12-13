using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Orvano.Infrastructure.Redaction;
using Orvano.Modules.Auth.UserSessions;

namespace Orvano.Modules.Auth.AccountReset;

/// <summary>
/// The token in a console password reset link (spec 0024): <c>orc_</c> and 48 characters of lowercase Crockford base32
/// over 30 random bytes, the refresh token's shape with its own prefix. Only its SHA-256 is stored. It never prints
/// itself: <see cref="ToString"/> is redacted and <see cref="Reveal"/> is the one way to the text.
/// </summary>
internal sealed class ResetToken
{
    [SecretPrefix]
    public const string Prefix = "orc_";

    private const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    private readonly string _text;

    private ResetToken(string text) => _text = text;

    /// <summary>SHA-256 over the UTF-8 bytes of the whole token: what the row holds and the lookup searches by.</summary>
    public byte[] Hash => SHA256.HashData(Encoding.UTF8.GetBytes(_text));

    /// <summary>A new token from <see cref="RandomNumberGenerator"/>.</summary>
    public static ResetToken Generate()
    {
        Span<byte> bytes = stackalloc byte[RefreshToken.RandomBytes];
        RandomNumberGenerator.Fill(bytes);
        return new ResetToken(Prefix + RefreshToken.Encode(bytes));
    }

    /// <summary>Parses the exact form <c>^orc_[0-9a-hjkmnp-tv-z]{48}$</c>: no trimming, no case folding.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out ResetToken? token)
    {
        token = null;
        if (text is null || text.Length != RefreshToken.Length || !text.StartsWith(Prefix, StringComparison.Ordinal))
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

        token = new ResetToken(text);
        return true;
    }

    /// <summary>The token's text, only to put it in the link.</summary>
    public string Reveal() => _text;

    /// <summary>Never the token.</summary>
    public override string ToString() => "orc_[redacted]";
}
