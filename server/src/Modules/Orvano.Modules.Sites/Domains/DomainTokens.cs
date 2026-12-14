using System.Security.Cryptography;

namespace Orvano.Modules.Sites.Domains;

/// <summary>
/// The verification token and its TXT record (spec 0083, AC-3): 20 random bytes as 32 lowercase Crockford base32 characters,
/// published by the domain's owner at <c>_orvano-challenge.&lt;domain&gt;</c> as <c>orvano-verify=&lt;token&gt;</c>. The token is
/// public by design (it sits in DNS); it still never reaches a log, event or audit row.
/// </summary>
internal static class DomainTokens
{
    public const string RecordPrefix = "_orvano-challenge.";

    public const string ValuePrefix = "orvano-verify=";

    public const int Length = 32;

    private const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    public static string New()
    {
        Span<byte> bytes = stackalloc byte[20];
        RandomNumberGenerator.Fill(bytes);
        Span<char> chars = stackalloc char[Length];
        var buffer = 0;
        var bits = 0;
        var index = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                chars[index++] = Alphabet[(buffer >> bits) & 31];
            }
        }

        return new string(chars);
    }

    public static string RecordName(string domain) => RecordPrefix + domain;

    public static string RecordValue(string token) => ValuePrefix + token;
}
