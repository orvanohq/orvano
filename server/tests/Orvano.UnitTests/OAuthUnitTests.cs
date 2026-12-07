using System.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Orvano.Modules.Auth.OAuth;

namespace Orvano.UnitTests;

/// <summary>The discovery rules and the Apple key check of spec 0022 (AC-2, AC-5, AC-16), with no network.</summary>
public sealed class OAuthUnitTests
{
    private static OpenIdConnectConfiguration Document(string issuer, string endpoints) => new()
    {
        Issuer = issuer,
        AuthorizationEndpoint = $"{endpoints}/authorize",
        TokenEndpoint = $"{endpoints}/token",
        JwksUri = $"{endpoints}/jwks",
    };

    [Theory]
    [InlineData("https://accounts.example.com/.well-known/openid-configuration", "https://accounts.example.com", "https://oauth2.example.net", null)]
    [InlineData("https://accounts.example.com/.well-known/openid-configuration", "https://other.example.com", "https://accounts.example.com", "issuer_origin")]
    [InlineData("https://accounts.example.com/.well-known/openid-configuration", "https://accounts.example.com:8443", "https://accounts.example.com", "issuer_origin")]
    [InlineData("https://accounts.example.com/.well-known/openid-configuration", "https://accounts.example.com", "http://accounts.example.com", "authorization_endpoint")]
    [InlineData("http://127.0.0.1:5000/google/.well-known/openid-configuration", "http://127.0.0.1:5000/google", "http://127.0.0.1:5000/google", null)]
    [InlineData("http://localhost:5000/.well-known/openid-configuration", "http://localhost:5000", "http://evil.example.com", "authorization_endpoint")]
    [InlineData("https://127.0.0.1:5000/.well-known/openid-configuration", "https://127.0.0.1:5000", "http://127.0.0.1:5000", "authorization_endpoint")]
    public void A_discovery_document_is_used_only_with_its_own_origin_and_secure_endpoints(string discovery, string issuer, string endpoints, string? problem) =>
        Assert.Equal(problem, DiscoveryRules.Problem(new Uri(discovery), Document(issuer, endpoints)));

    [Fact]
    public void An_http_token_endpoint_behind_an_https_discovery_is_refused()
    {
        var document = Document("https://accounts.example.com", "https://accounts.example.com");
        document.TokenEndpoint = "http://accounts.example.com/token";

        Assert.Equal("token_endpoint", DiscoveryRules.Problem(new Uri("https://accounts.example.com/.well-known/openid-configuration"), document));
    }

    [Theory]
    [InlineData("https://accounts.google.com/.well-known/openid-configuration", true)]
    [InlineData("http://127.0.0.1:8080/x", true)]
    [InlineData("http://localhost/x", true)]
    [InlineData("http://app.localhost/x", true)]
    [InlineData("http://[::1]:8080/x", true)]
    [InlineData("http://accounts.example.com/x", false)]
    [InlineData("https://user:pw@accounts.example.com/x", false)]
    [InlineData("not a url", false)]
    public void A_discovery_url_is_https_or_http_on_loopback(string url, bool allowed) =>
        Assert.Equal(allowed, DiscoveryRules.IsAllowedUrl(url));

    [Fact]
    public void Only_a_pkcs8_p256_private_key_passes()
    {
        using var p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var rsa = RSA.Create(2048);

        Assert.True(AppleClientSecret.IsP256PrivateKey(p256.ExportPkcs8PrivateKeyPem()));
        Assert.False(AppleClientSecret.IsP256PrivateKey(p384.ExportPkcs8PrivateKeyPem()));
        Assert.False(AppleClientSecret.IsP256PrivateKey(rsa.ExportPkcs8PrivateKeyPem()));
        Assert.False(AppleClientSecret.IsP256PrivateKey(p256.ExportSubjectPublicKeyInfoPem()));
        Assert.False(AppleClientSecret.IsP256PrivateKey("-----BEGIN PRIVATE KEY-----\nbroken\n-----END PRIVATE KEY-----"));
    }

    [Fact]
    public void The_apple_client_secret_carries_the_claims_apple_asks_for_and_signs_again_each_time()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = key.ExportPkcs8PrivateKeyPem();
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

        var first = new JsonWebToken(AppleClientSecret.Create(pem, "TEAM123456", "KEY1234567", "com.example.signin", "https://appleid.apple.com", now));
        var second = new JsonWebToken(AppleClientSecret.Create(pem, "TEAM123456", "KEY1234567", "com.example.signin", "https://appleid.apple.com", now));

        Assert.Equal("ES256", first.Alg);
        Assert.Equal("KEY1234567", first.Kid);
        Assert.Equal("TEAM123456", first.Issuer);
        Assert.Equal("com.example.signin", first.Subject);
        Assert.Equal(["https://appleid.apple.com"], first.Audiences);
        Assert.Equal(now.UtcDateTime, first.IssuedAt);
        Assert.Equal(now.AddMinutes(5).UtcDateTime, first.ValidTo);
        Assert.NotEqual(first.EncodedSignature, second.EncodedSignature);
    }
}
