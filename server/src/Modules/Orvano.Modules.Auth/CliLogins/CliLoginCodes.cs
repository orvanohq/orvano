using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Orvano.Infrastructure.Redaction;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Auth.UserSessions;

namespace Orvano.Modules.Auth.CliLogins;

/// <summary>A new device code: the text the CLI keeps, and the SHA-256 of its raw bytes the row keeps.</summary>
internal sealed record NewDeviceCode(string Text, byte[] Hash);

/// <summary>
/// The two codes of a CLI sign in request (spec 0031, "Tokens and formats"). The device code is 32 random bytes in
/// base64url without padding, stored as the SHA-256 of the raw bytes. The user code is 8 letters of
/// <see cref="UserCodeAlphabet"/> (no vowels, so no words), shown <c>XXXX-XXXX</c> and stored as an
/// <see cref="IKeyedHash"/> under <see cref="UserCodePurpose"/>.
/// </summary>
internal static class CliLoginCodes
{
    public const int DeviceCodeBytes = 32;
    public const int DeviceCodeLength = 43;
    public const int UserCodeLength = 8;
    public const string UserCodeAlphabet = "BCDFGHJKLMNPQRSTVWXZ";
    public const string UserCodePurpose = "auth.cli_login.user_code";

    public static NewDeviceCode CreateDeviceCode()
    {
        var raw = RandomNumberGenerator.GetBytes(DeviceCodeBytes);
        try
        {
            return new NewDeviceCode(WebEncoders.Base64UrlEncode(raw), SHA256.HashData(raw));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    /// <summary>The hash of a device code, or <see langword="null"/> when it is not 43 base64url characters.</summary>
    public static byte[]? HashDeviceCode(string? text)
    {
        if (text is not { Length: DeviceCodeLength } || !text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            return null;
        }

        byte[] raw;
        try
        {
            raw = WebEncoders.Base64UrlDecode(text);
        }
        catch (FormatException)
        {
            return null;
        }

        try
        {
            return raw.Length == DeviceCodeBytes ? SHA256.HashData(raw) : null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    /// <summary>A new user code, normalized (8 letters, no dash).</summary>
    public static string CreateUserCode()
    {
        Span<char> code = stackalloc char[UserCodeLength];
        for (var i = 0; i < code.Length; i++)
        {
            code[i] = UserCodeAlphabet[RandomNumberGenerator.GetInt32(UserCodeAlphabet.Length)];
        }

        return new string(code);
    }

    /// <summary>
    /// A typed user code in its normalized form: spaces and <c>-</c> removed, upper case. <see langword="false"/> for any
    /// other length or letter.
    /// </summary>
    public static bool TryNormalize(string? typed, [NotNullWhen(true)] out string? code)
    {
        code = null;
        if (typed is null || typed.Length > 32)
        {
            return false;
        }

        var builder = new StringBuilder(UserCodeLength);
        foreach (var c in typed)
        {
            if (c is ' ' or '-')
            {
                continue;
            }

            var upper = char.ToUpperInvariant(c);
            if (!UserCodeAlphabet.Contains(upper, StringComparison.Ordinal) || builder.Length == UserCodeLength)
            {
                return false;
            }

            builder.Append(upper);
        }

        if (builder.Length != UserCodeLength)
        {
            return false;
        }

        code = builder.ToString();
        return true;
    }

    /// <summary><c>XXXX-XXXX</c>.</summary>
    public static string Format(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        return string.Create(CultureInfo.InvariantCulture, $"{code[..4]}-{code[4..]}");
    }

    public static byte[] HashUserCode(IKeyedHash keyedHash, string normalized)
    {
        ArgumentNullException.ThrowIfNull(keyedHash);
        return keyedHash.Compute(UserCodePurpose, Encoding.ASCII.GetBytes(normalized));
    }

    /// <summary>
    /// The network the start throttle counts an address in (spec 0031, AC-1): an IPv4 address alone, an IPv6 address
    /// by its <c>/64</c>, as <c>inet</c> text for <c>client_ip &lt;&lt;= $n::inet</c>. <see langword="null"/> for no address.
    /// </summary>
    public static string? ThrottleNetwork(IPAddress? address)
    {
        if (address is null)
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address + "/32";
        }

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    /// <summary>The address as the row stores it: an IPv4 mapped address as IPv4, so the throttle finds it.</summary>
    public static IPAddress? Stored(IPAddress? address) => address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;
}

/// <summary>
/// The token of a CLI login (spec 0031): <c>orl_</c> and 48 characters of lowercase Crockford base32 over 30 random
/// bytes, the refresh token's shape with its own prefix. Only its SHA-256 is stored, in
/// <c>auth.account_sessions.token_hash</c>. It never prints itself.
/// </summary>
internal sealed class CliToken
{
    [SecretPrefix]
    public const string Prefix = "orl_";

    private const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    private readonly string _text;

    private CliToken(string text) => _text = text;

    /// <summary>SHA-256 over the UTF-8 bytes of the whole token.</summary>
    public byte[] Hash => SHA256.HashData(Encoding.UTF8.GetBytes(_text));

    public static CliToken Generate()
    {
        Span<byte> bytes = stackalloc byte[RefreshToken.RandomBytes];
        RandomNumberGenerator.Fill(bytes);
        return new CliToken(Prefix + RefreshToken.Encode(bytes));
    }

    /// <summary>Parses the exact form <c>^orl_[0-9a-hjkmnp-tv-z]{48}$</c>: no trimming, no case folding.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out CliToken? token)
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

        token = new CliToken(text);
        return true;
    }

    /// <summary>The token's text, only to hand it to the CLI once.</summary>
    public string Reveal() => _text;

    /// <summary>Never the token.</summary>
    public override string ToString() => "orl_[redacted]";
}
