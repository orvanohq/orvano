using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Orvano.Infrastructure.Redaction;
using Orvano.Modules.Auth.UserSessions;

namespace Orvano.Modules.Auth.EmailLinks;

/// <summary>
/// The token in an emailed link (spec 0018, "Tokens, links and formats"): <c>ore_</c> and 48 characters of lowercase
/// Crockford base32 over 30 random bytes, the refresh token's shape with its own prefix. Only its SHA-256 is stored.
/// It never prints itself: <see cref="ToString"/> is redacted and <see cref="Reveal"/> is the one way to the text.
/// </summary>
internal sealed class EmailToken
{
    [SecretPrefix]
    public const string Prefix = "ore_";

    private const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    private readonly string _text;

    private EmailToken(string text) => _text = text;

    /// <summary>SHA-256 over the UTF-8 bytes of the whole token: what the row holds and the lookup searches by.</summary>
    public byte[] Hash => SHA256.HashData(Encoding.UTF8.GetBytes(_text));

    /// <summary>A new token from <see cref="RandomNumberGenerator"/>.</summary>
    public static EmailToken Generate()
    {
        Span<byte> bytes = stackalloc byte[RefreshToken.RandomBytes];
        RandomNumberGenerator.Fill(bytes);
        return new EmailToken(Prefix + RefreshToken.Encode(bytes));
    }

    /// <summary>Parses the exact form <c>^ore_[0-9a-hjkmnp-tv-z]{48}$</c>: no trimming, no case folding.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out EmailToken? token)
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

        token = new EmailToken(text);
        return true;
    }

    /// <summary>The token's text, only to put it in the link.</summary>
    public string Reveal() => _text;

    /// <summary>Never the token.</summary>
    public override string ToString() => "ore_[redacted]";
}

/// <summary>The kinds of email token and the action each link carries.</summary>
internal static class EmailTokenKinds
{
    /// <summary>Proves the email (<c>auth.verify_email</c>).</summary>
    public const string Verification = "verification";

    /// <summary>Sets a new password (<c>auth.reset_password</c>).</summary>
    public const string PasswordReset = "password_reset";

    /// <summary>The <c>orvano_action</c> of a magic link (spec 0021), whose token lives in <c>auth.sign_in_tokens</c>.</summary>
    public const string MagicLinkAction = "magic_link";

    /// <summary>The <c>orvano_action</c> of a link of this kind.</summary>
    public static string ActionOf(string kind) => kind == Verification ? "verify_email" : "reset_password";
}
