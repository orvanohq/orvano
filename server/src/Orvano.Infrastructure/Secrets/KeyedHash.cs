using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Orvano.Infrastructure.Secrets;

/// <summary>
/// A keyed hash (spec 0021): HMAC-SHA256 under a key derived from the instance master key for a named purpose, so a
/// value with few possible inputs (a six digit passcode) cannot be found again from a database dump, which never holds
/// the key. Rotating the master key changes every purpose's key, so hashes made before a rotation no longer match.
/// </summary>
public interface IKeyedHash
{
    /// <summary>
    /// The 32 byte HMAC-SHA256 of <paramref name="data"/> under the key of <paramref name="purpose"/>, which matches
    /// <c>^[a-z][a-z0-9_.]{0,62}$</c> (an <see cref="ArgumentException"/> otherwise).
    /// </summary>
    byte[] Compute(string purpose, ReadOnlySpan<byte> data);
}

/// <summary>The keyed hash over <see cref="MasterKeyring"/>; the master key is read on first use only.</summary>
internal sealed partial class KeyedHash(MasterKeyring ring) : IKeyedHash
{
    public byte[] Compute(string purpose, ReadOnlySpan<byte> data)
    {
        if (purpose is null || !PurposePattern().IsMatch(purpose))
        {
            throw new ArgumentException("A keyed hash purpose is 1 to 63 lowercase letters, digits, dots and underscores, starting with a letter.", nameof(purpose));
        }

        return HMACSHA256.HashData(ring.KeyedHashKey(purpose), data);
    }

    [GeneratedRegex("^[a-z][a-z0-9_.]{0,62}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex PurposePattern();
}
