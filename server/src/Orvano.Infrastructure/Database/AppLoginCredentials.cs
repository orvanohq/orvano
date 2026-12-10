using System.Security.Cryptography;
using System.Text;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// The app login's password and its SCRAM verifier (spec 0005, "Two logins"). The password is derived from the owner
/// password, so it never needs to be stored; Postgres only ever receives the verifier.
/// </summary>
internal static class AppLoginCredentials
{
    private const int Iterations = 4096;
    private static readonly byte[] Salt = Encoding.UTF8.GetBytes("orvano/db/runtime-login/v1");

    /// <summary>The lowercase hex of HKDF-SHA256 over the owner password, 32 bytes, with the app login name as info.</summary>
    public static string DerivePassword(string ownerPassword, string appLogin) => DerivePassword(ownerPassword, appLogin, Salt);

    /// <summary>The same derivation with another salt, so each kind of login gets its own passwords (spec 0039 uses <c>orvano/db/sql-login/v1</c>).</summary>
    public static string DerivePassword(string ownerPassword, string login, ReadOnlySpan<byte> salt)
    {
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(ownerPassword), 32, salt.ToArray(), Encoding.UTF8.GetBytes(login));
        return Convert.ToHexStringLower(key);
    }

    /// <summary>
    /// The verifier Postgres stores for a password: <c>SCRAM-SHA-256$4096:&lt;salt&gt;$&lt;StoredKey&gt;:&lt;ServerKey&gt;</c>,
    /// each part in standard base64 (RFC 5802, RFC 7677). The password is plain ASCII, so SASLprep leaves it unchanged.
    /// </summary>
    public static string ComputeScramVerifier(string password, ReadOnlySpan<byte> salt)
    {
        var salted = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        var clientKey = HMACSHA256.HashData(salted, "Client Key"u8);
        var storedKey = SHA256.HashData(clientKey);
        var serverKey = HMACSHA256.HashData(salted, "Server Key"u8);
        return $"SCRAM-SHA-256${Iterations}:{Convert.ToBase64String(salt)}${Convert.ToBase64String(storedKey)}:{Convert.ToBase64String(serverKey)}";
    }

    /// <summary>A verifier with a fresh random 16 byte salt.</summary>
    public static string NewScramVerifier(string password) => ComputeScramVerifier(password, RandomNumberGenerator.GetBytes(16));
}
