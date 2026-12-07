using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>
/// What the native ID token check of spec 0025 (AC-1, AC-2) answers: the verified claims and the token's <c>exp</c>,
/// else the first failed check, else that the provider's keys could not be read.
/// </summary>
internal sealed record NativeTokenCheck(ProviderClaims? Claims, DateTimeOffset ExpiresAt, string? FailedCheck, ProviderFailure? Unavailable)
{
    public static NativeTokenCheck Failed(string check) => new(null, default, check, null);
}

/// <summary>
/// The claim checks of a native ID token (spec 0025, AC-1), after its signature: issuer, audience, expiry, issued at,
/// subject and nonce, in that order. Every failure names its check from a fixed list, never a claim value.
/// </summary>
internal static class IdTokenCheck
{
    /// <summary>The skew allowed on <c>exp</c> and <c>iat</c>: one minute.</summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(1);

    /// <summary>The longest <c>id_token</c> a request may send.</summary>
    public const int MaxTokenLength = 8192;

    public const string Signature = "signature";
    public const string Issuer = "issuer";
    public const string Audience = "audience";
    public const string Expired = "expired";
    public const string IssuedAt = "issued_at";
    public const string Subject = "subject";
    public const string Nonce = "nonce";
    public const string Used = "used";

    /// <summary>The value the token's <c>nonce</c> claim must hold: the lowercase hex of <c>SHA256(UTF8(nonce))</c>.</summary>
    public static string NonceHash(string nonce) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nonce)));

    /// <summary>The key of <c>auth.used_id_tokens</c>: <c>SHA256(UTF8(id_token))</c>.</summary>
    public static byte[] TokenHash(string idToken) => SHA256.HashData(Encoding.UTF8.GetBytes(idToken));

    /// <summary>Checks the claims of a token whose signature already verified.</summary>
    public static NativeTokenCheck Claims(JsonWebToken token, OAuthProvider provider, IReadOnlyList<string> issuers, string nonce, string? requestName,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(provider);
        if (!token.TryGetPayloadValue<string>(JwtRegisteredClaimNames.Iss, out var issuer) || !issuers.Contains(issuer, StringComparer.Ordinal))
        {
            return NativeTokenCheck.Failed(Issuer);
        }

        if (!token.Audiences.Any(provider.AcceptsAudience))
        {
            return NativeTokenCheck.Failed(Audience);
        }

        if (!token.TryGetPayloadValue<long>(JwtRegisteredClaimNames.Exp, out var exp) || DateTimeOffset.FromUnixTimeSeconds(exp) <= now - ClockSkew)
        {
            return NativeTokenCheck.Failed(Expired);
        }

        if (!token.TryGetPayloadValue<long>(JwtRegisteredClaimNames.Iat, out var iat) || DateTimeOffset.FromUnixTimeSeconds(iat) > now + ClockSkew)
        {
            return NativeTokenCheck.Failed(IssuedAt);
        }

        var subject = token.TryGetPayloadValue<string>(JwtRegisteredClaimNames.Sub, out var sub) ? sub : null;
        if (string.IsNullOrEmpty(subject) || subject.Length > 255)
        {
            return NativeTokenCheck.Failed(Subject);
        }

        if (!token.TryGetPayloadValue<string>(JwtRegisteredClaimNames.Nonce, out var tokenNonce) || !string.Equals(tokenNonce, NonceHash(nonce), StringComparison.Ordinal))
        {
            return NativeTokenCheck.Failed(Nonce);
        }

        var email = token.TryGetPayloadValue<string>(JwtRegisteredClaimNames.Email, out var emailValue) && !string.IsNullOrWhiteSpace(emailValue) ? emailValue : null;
        var name = (token.TryGetPayloadValue<string>("name", out var nameValue) ? ProviderClient.CleanName(nameValue) : null) ?? ProviderClient.CleanName(requestName);
        return new NativeTokenCheck(new ProviderClaims(subject, email, ProviderClient.EmailVerified(token), name), DateTimeOffset.FromUnixTimeSeconds(exp), null, null);
    }
}

/// <summary>The native ID token check (spec 0025, AC-1): the signature against the provider's keys, then <see cref="IdTokenCheck"/>.</summary>
internal sealed partial class ProviderClient
{
    /// <summary>
    /// Checks a token from Google's or Apple's sign in sheet. The signature uses the keys of the provider's discovery
    /// document, read again once when the token names a key the cached set lacks; only <c>RS256</c> passes.
    /// </summary>
    public async Task<NativeTokenCheck> CheckNativeAsync(OAuthProvider provider, string idToken, string nonce, string? requestName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var (document, failure) = await DiscoverAsync(provider.Provider, cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            return new NativeTokenCheck(null, default, null, failure);
        }

        var handler = new JsonWebTokenHandler { MapInboundClaims = false };
        var parameters = new TokenValidationParameters
        {
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = false,
            RequireExpirationTime = false,
            RequireSignedTokens = true,
            IssuerSigningKeys = document.SigningKeys,
            TryAllIssuerSigningKeys = false,
        };

        var result = await handler.ValidateTokenAsync(idToken, parameters).ConfigureAwait(false);
        if (!result.IsValid && result.Exception is SecurityTokenSignatureKeyNotFoundException)
        {
            // A key the cached set does not have: the provider may have rotated, so read the keys again once.
            _managers[options.Value.OAuth.For(provider.Provider).DiscoveryUrl].RequestRefresh();
            var refreshed = await DiscoverAsync(provider.Provider, cancellationToken).ConfigureAwait(false);
            if (refreshed.Document is null)
            {
                return new NativeTokenCheck(null, default, null, refreshed.Failure);
            }

            document = refreshed.Document;
            parameters.IssuerSigningKeys = document.SigningKeys;
            result = await handler.ValidateTokenAsync(idToken, parameters).ConfigureAwait(false);
        }

        if (!result.IsValid || result.SecurityToken is not JsonWebToken token)
        {
            return NativeTokenCheck.Failed(IdTokenCheck.Signature);
        }

        return IdTokenCheck.Claims(token, provider, IssuersOf(provider.Provider, document.Issuer), nonce, requestName, time.GetUtcNow());
    }
}
