using System.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>
/// Apple's client secret (spec 0022, "Apple's client secret"): a fresh ES256 JWT for each code exchange, signed with the
/// project's Sign in with Apple key, living 5 minutes, never cached or stored.
/// </summary>
internal static class AppleClientSecret
{
    /// <summary>How long one client secret lives.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The JWT: header <c>kid</c> the key ID; claims <c>iss</c> the team ID, <c>sub</c> the client ID, <c>aud</c> Apple's
    /// issuer, <c>iat</c> now and <c>exp</c> now plus <see cref="Lifetime"/>. The key is imported for this call and disposed.
    /// </summary>
    public static string Create(string privateKeyPem, string teamId, string keyId, string clientId, string audience, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(privateKeyPem);
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(privateKeyPem);
        var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };
        return handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = teamId,
            Audience = audience,
            IssuedAt = now.UtcDateTime,
            Expires = (now + Lifetime).UtcDateTime,
            Claims = new Dictionary<string, object> { [JwtRegisteredClaimNames.Sub] = clientId },
            // IdentityModel caches signature providers by key ID; the key is disposed after this call, so a cached
            // provider would hold a dead key on the next exchange.
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(ecdsa) { KeyId = keyId }, SecurityAlgorithms.EcdsaSha256)
            {
                CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false },
            },
        });
    }

    /// <summary>Whether the PEM is a PKCS#8 P-256 private key (spec 0022, AC-2).</summary>
    public static bool IsP256PrivateKey(string pem)
    {
        ArgumentNullException.ThrowIfNull(pem);
        if (!pem.Contains("-----BEGIN PRIVATE KEY-----", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(pem);
            var parameters = ecdsa.ExportParameters(includePrivateParameters: true);
            return parameters.D is { Length: > 0 } && parameters.Curve.IsNamed
                && (parameters.Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value || parameters.Curve.Oid.FriendlyName == ECCurve.NamedCurves.nistP256.Oid.FriendlyName);
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
            return false;
        }
    }
}
