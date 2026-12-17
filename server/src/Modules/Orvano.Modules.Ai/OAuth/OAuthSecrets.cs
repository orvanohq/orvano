using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Orvano.Infrastructure.Secrets;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>
/// The OAuth server's random values (spec 0063): a request handle and a code are each 32 random bytes in base64url
/// without padding, 43 characters, stored only as the SHA-256 of their bytes. Also the PKCE <c>S256</c> check.
/// </summary>
internal static class OAuthSecrets
{
    /// <summary>The length of a handle or code in base64url.</summary>
    public const int Length = 43;

    /// <summary>A new handle or code and the hash to store.</summary>
    public static (string Value, byte[] Hash) New()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        var value = Base64Url.EncodeToString(bytes);
        return (value, SHA256.HashData(bytes));
    }

    /// <summary>The stored hash of a handle or code, or <see langword="null"/> when it is not 43 base64url characters (no lookup is made then).</summary>
    public static byte[]? HashOf(string? value)
    {
        if (value is not { Length: Length } || !value.All(IsBase64UrlChar))
        {
            return null;
        }

        Span<byte> bytes = stackalloc byte[32];
        return Base64Url.TryDecodeFromChars(value, bytes, out var written) && written == 32 ? SHA256.HashData(bytes) : null;
    }

    /// <summary>
    /// The tag of one sign in request (spec 0097, SR-02): base64url of the <see cref="IKeyedHash"/> purpose
    /// <c>ai.oauth.consent</c> over the request's stored handle hash, 43 characters. <c>agent_authorization.get</c>
    /// answers it and approve must send it back, so a person approves only the request their page showed, even when the
    /// browser's cookie was replaced by a later sign in. It names the request without revealing its handle.
    /// </summary>
    public static string ConsentTag(IKeyedHash keyedHash, byte[] handleHash) =>
        Base64Url.EncodeToString(keyedHash.Compute("ai.oauth.consent", handleHash));

    /// <summary>Whether <paramref name="sent"/> is the tag of the request with <paramref name="handleHash"/>, compared in fixed time.</summary>
    public static bool ConsentTagMatches(IKeyedHash keyedHash, byte[] handleHash, string? sent) =>
        sent is not null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(ConsentTag(keyedHash, handleHash)), Encoding.ASCII.GetBytes(sent));

    /// <summary>A PKCE challenge or verifier: 43 to 128 characters of <c>[A-Za-z0-9-._~]</c> (RFC 7636).</summary>
    public static bool IsPkceValue(string? value) =>
        value is { Length: >= 43 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~');

    /// <summary>Whether <c>BASE64URL(SHA256(verifier))</c> equals the stored challenge, compared in fixed time.</summary>
    public static bool VerifierMatches(string verifier, string challenge)
    {
        var expected = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(challenge));
    }

    /// <summary>
    /// The address a per address limit counts: an IPv4 address as it is, an IPv6 one by its <c>/64</c> (spec 0063,
    /// "Value sourcing"). <see langword="null"/> counts as one shared unknown address.
    /// </summary>
    public static IPAddress? LimitKey(IPAddress? address)
    {
        if (address is null)
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address;
        }

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes);
    }

    private static bool IsBase64UrlChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';
}
