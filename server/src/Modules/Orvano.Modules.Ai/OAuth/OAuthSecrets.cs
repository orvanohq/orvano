using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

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
