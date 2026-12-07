using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.IdentityModel.Tokens;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Auth.EmailLinks;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>
/// The PKCE values of spec 0022 ("Tokens and formats"): the app's challenge and verifier, checked at sign in, and the
/// verifier and nonce Orvano derives from a flow's state with <see cref="IKeyedHash"/>, so neither is ever stored.
/// </summary>
internal static partial class PkceChallenge
{
    /// <summary>The only challenge method: SHA-256.</summary>
    public const string S256 = "S256";

    private const string VerifierPurpose = "auth.oauth.verifier";

    private const string NoncePurpose = "auth.oauth.nonce";

    /// <summary>A challenge as the start accepts it: 43 base64url characters (a SHA-256).</summary>
    public static bool IsChallenge(string? text) => text is not null && ChallengeFormat().IsMatch(text);

    /// <summary>A verifier as RFC 7636 allows it: 43 to 128 characters from <c>[A-Za-z0-9._~-]</c>.</summary>
    public static bool IsVerifier(string? text) => text is not null && VerifierFormat().IsMatch(text);

    /// <summary><c>BASE64URL(SHA256(ASCII(verifier)))</c>.</summary>
    public static string ChallengeOf(string verifier)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        return Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
    }

    /// <summary>Whether <paramref name="verifier"/> is the one behind <paramref name="challenge"/>, compared in fixed time.</summary>
    public static bool Matches(string challenge, string verifier)
    {
        ArgumentNullException.ThrowIfNull(challenge);
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(ChallengeOf(verifier)), Encoding.ASCII.GetBytes(challenge));
    }

    /// <summary>Orvano's own PKCE verifier to Google for the flow of <paramref name="state"/>.</summary>
    public static string VerifierFor(IKeyedHash keyedHash, EmailToken state) => Derive(keyedHash, VerifierPurpose, state);

    /// <summary>The nonce the provider must echo in the ID token of the flow of <paramref name="state"/>.</summary>
    public static string NonceFor(IKeyedHash keyedHash, EmailToken state) => Derive(keyedHash, NoncePurpose, state);

    private static string Derive(IKeyedHash keyedHash, string purpose, EmailToken state)
    {
        ArgumentNullException.ThrowIfNull(keyedHash);
        ArgumentNullException.ThrowIfNull(state);
        return Base64UrlEncoder.Encode(keyedHash.Compute(purpose, Encoding.UTF8.GetBytes(state.Reveal())));
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{43}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChallengeFormat();

    [GeneratedRegex("^[A-Za-z0-9._~-]{43,128}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex VerifierFormat();
}
