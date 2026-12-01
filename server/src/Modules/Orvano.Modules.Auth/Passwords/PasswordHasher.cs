using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NSec.Cryptography;

namespace Orvano.Modules.Auth.Passwords;

/// <summary>The outcome of checking a password against a stored hash.</summary>
/// <param name="Valid">The password matches.</param>
/// <param name="NeedsUpgrade">The stored hash uses another algorithm or version, or weaker settings than the current ones.</param>
internal readonly record struct PasswordCheck(bool Valid, bool NeedsUpgrade);

/// <summary>Hashes and checks passwords. A seam for tests (counting, slow and blocked hashers); production uses <see cref="Argon2idPasswordHasher"/>.</summary>
internal interface IPasswordHasher
{
    /// <summary>A PHC string for the password, already NFKC normalized.</summary>
    string Hash(string normalizedPassword);

    /// <summary>Checks the password, already NFKC normalized, against a stored PHC string. A string it cannot read never matches.</summary>
    PasswordCheck Verify(string normalizedPassword, string stored);
}

/// <summary>
/// Argon2id through NSec (libsodium) with <c>m=65536</c>, <c>t=3</c>, <c>p=1</c>, a 16 byte salt and a 32 byte hash,
/// stored as <c>$argon2id$v=19$m=65536,t=3,p=1$&lt;salt&gt;$&lt;hash&gt;</c> in base64 without padding (spec 0010,
/// "Tokens and formats"). Verify reads the stored settings, so older rows keep working.
/// </summary>
internal sealed class Argon2idPasswordHasher : IPasswordHasher
{
    public const int MemoryKib = 65_536;
    public const int Passes = 3;
    public const int Parallelism = 1;
    public const int SaltBytes = 16;
    public const int HashBytes = 32;
    public const int Version = 19;

    public string Hash(string normalizedPassword)
    {
        ArgumentNullException.ThrowIfNull(normalizedPassword);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Derive(normalizedPassword, salt, MemoryKib, Passes, HashBytes);
        return Format(MemoryKib, Passes, Parallelism, salt, hash);
    }

    public PasswordCheck Verify(string normalizedPassword, string stored)
    {
        ArgumentNullException.ThrowIfNull(normalizedPassword);
        if (!TryParse(stored, out var phc))
        {
            return new PasswordCheck(false, false);
        }

        byte[] actual;
        try
        {
            actual = Derive(normalizedPassword, phc.Salt, phc.MemoryKib, phc.Passes, phc.Hash.Length);
        }
        catch (ArgumentException)
        {
            return new PasswordCheck(false, false);
        }

        var valid = CryptographicOperations.FixedTimeEquals(actual, phc.Hash);
        var needsUpgrade = phc.Version != Version || phc.MemoryKib < MemoryKib || phc.Passes < Passes;
        return new PasswordCheck(valid, valid && needsUpgrade);
    }

    /// <summary>A PHC string for any settings: used to write old style rows in tests.</summary>
    internal static string HashWith(string normalizedPassword, int memoryKib, int passes)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        return Format(memoryKib, passes, Parallelism, salt, Derive(normalizedPassword, salt, memoryKib, passes, HashBytes));
    }

    internal static bool TryParse(string? stored, out Phc phc)
    {
        phc = default;
        // $argon2id$v=19$m=65536,t=3,p=1$salt$hash splits into "", "argon2id", "v=19", "m=...", salt, hash.
        var parts = (stored ?? "").Split('$');
        if (parts.Length != 6 || parts[0].Length != 0 || parts[1] != "argon2id" || !parts[2].StartsWith("v=", StringComparison.Ordinal)
            || !int.TryParse(parts[2].AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var version))
        {
            return false;
        }

        int? m = null, t = null, p = null;
        foreach (var pair in parts[3].Split(','))
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0 || !int.TryParse(pair.AsSpan(equals + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                return false;
            }

            switch (pair[..equals])
            {
                case "m": m = value; break;
                case "t": t = value; break;
                case "p": p = value; break;
                default: return false;
            }
        }

        if (m is not { } memory || t is not { } passes || p is not 1
            || !TryDecode(parts[4], out var salt) || salt.Length != SaltBytes
            || !TryDecode(parts[5], out var hash) || hash.Length is < 16 or > 64)
        {
            return false;
        }

        phc = new Phc(version, memory, passes, salt, hash);
        return true;
    }

    private static byte[] Derive(string password, byte[] salt, int memoryKib, int passes, int length)
    {
        var parameters = new Argon2Parameters { DegreeOfParallelism = Parallelism, MemorySize = memoryKib, NumberOfPasses = passes };
        var algorithm = PasswordBasedKeyDerivationAlgorithm.Argon2id(parameters);
        var bytes = Encoding.UTF8.GetBytes(password);
        try
        {
            return algorithm.DeriveBytes(bytes, salt, length);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string Format(int memoryKib, int passes, int parallelism, byte[] salt, byte[] hash) =>
        string.Create(CultureInfo.InvariantCulture, $"$argon2id$v={Version}$m={memoryKib},t={passes},p={parallelism}${Encode(salt)}${Encode(hash)}");

    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=');

    private static bool TryDecode(string text, out byte[] bytes)
    {
        bytes = [];
        if (text.Length == 0 || text.Contains('=', StringComparison.Ordinal))
        {
            return false;
        }

        var padded = text + new string('=', (4 - (text.Length % 4)) % 4);
        var buffer = new byte[padded.Length];
        if (!Convert.TryFromBase64String(padded, buffer, out var written))
        {
            return false;
        }

        bytes = buffer[..written];
        return true;
    }

    internal readonly record struct Phc(int Version, int MemoryKib, int Passes, byte[] Salt, byte[] Hash);
}
