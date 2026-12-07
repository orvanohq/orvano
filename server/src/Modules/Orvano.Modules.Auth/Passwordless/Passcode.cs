using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Passwordless;

/// <summary>
/// The six digit sign in code (spec 0021, "Tokens, codes and formats"): made by <see cref="RandomNumberGenerator"/>,
/// stored only as an HMAC-SHA256 under the <c>auth.passcode</c> keyed hash over the project, the email and the code,
/// so a database dump does not reveal it. Five wrong tries end a code.
/// </summary>
internal static class Passcode
{
    /// <summary>The number of digits.</summary>
    public const int Length = 6;

    /// <summary>Wrong tries that end a code.</summary>
    public const int MaxFailedAttempts = 5;

    /// <summary>The keyed hash purpose.</summary>
    public const string Purpose = "auth.passcode";

    /// <summary>A new code, <c>000000</c> to <c>999999</c> with leading zeros kept.</summary>
    public static string Generate() => RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);

    /// <summary>
    /// Trims the code, removes spaces and hyphens inside it, and accepts exactly six ASCII digits. Anything else is
    /// refused before any read.
    /// </summary>
    public static bool TryNormalize(string? text, [NotNullWhen(true)] out string? code)
    {
        code = null;
        if (text is null || text.Length > 64)
        {
            return false;
        }

        var builder = new StringBuilder(Length);
        foreach (var c in text.Trim())
        {
            if (c is ' ' or '-')
            {
                continue;
            }

            if (c is < '0' or > '9' || builder.Length == Length)
            {
                return false;
            }

            builder.Append(c);
        }

        if (builder.Length != Length)
        {
            return false;
        }

        code = builder.ToString();
        return true;
    }

    /// <summary>The stored hash: the 16 bytes of the project ID, the UTF-8 email, a zero byte, and the six digits.</summary>
    public static byte[] Hash(IKeyedHash keyedHash, ProjectId projectId, string emailNormalized, string code)
    {
        ArgumentNullException.ThrowIfNull(keyedHash);
        ArgumentNullException.ThrowIfNull(emailNormalized);
        ArgumentNullException.ThrowIfNull(code);
        var emailBytes = Encoding.UTF8.GetByteCount(emailNormalized);
        var data = new byte[16 + emailBytes + 1 + Length];
        projectId.Value.TryWriteBytes(data.AsSpan(0, 16), bigEndian: true, out _);
        Encoding.UTF8.GetBytes(emailNormalized, data.AsSpan(16, emailBytes));
        data[16 + emailBytes] = 0;
        Encoding.ASCII.GetBytes(code, data.AsSpan(17 + emailBytes));
        try
        {
            return keyedHash.Compute(Purpose, data);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    /// <summary>Whether two hashes are equal, in fixed time.</summary>
    public static bool Matches(byte[] stored, byte[] computed) => CryptographicOperations.FixedTimeEquals(stored, computed);
}
