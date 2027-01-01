using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Orvano.Wire.Ids;
using Orvano.Wire.Json;

namespace Orvano.Modules.Auth.UserSessions.Tokens;

/// <summary>The claims of a well formed access token, before its signature is checked.</summary>
/// <param name="Token">The compact token, for the signature check.</param>
/// <param name="KeyId">The <c>kid</c>: the signing key that should verify it.</param>
/// <param name="ProjectId">The <c>aud</c>.</param>
/// <param name="UserId">The <c>sub</c>.</param>
/// <param name="SessionId">The <c>sid</c>.</param>
/// <param name="IssuedAt">The <c>iat</c>.</param>
/// <param name="ExpiresAt">The <c>exp</c>.</param>
internal sealed record AccessTokenClaims(string Token, SigningKeyId KeyId, ProjectId ProjectId, UserId UserId, UserSessionId SessionId, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt);

/// <summary>
/// Reads an access token (spec 0016, "Reading an access token"): the shape and claims first, with no key and no read;
/// then the signature with one key only, through <see cref="JsonWebTokenHandler"/>.
/// </summary>
internal static class AccessTokenReader
{
    public const int MaxLength = 4096;
    public static readonly TimeSpan MaxFutureIssuedAt = TimeSpan.FromSeconds(60);

    private static readonly string[] RefusedHeaders = ["jku", "jwk", "x5u", "x5c", "crit"];
    private static readonly HashSet<string> Claims = ["iss", "aud", "sub", "sid", "iat", "exp"];

    /// <summary>Spec 0027: a token signed before labels existed has no <c>labels</c> claim, and is read the same.</summary>
    private const string LabelsClaim = "labels";
    private static readonly JsonWebTokenHandler Handler = new() { MapInboundClaims = false };

    /// <summary>
    /// Whether the token has the shape of an Orvano access token: three base64url segments, at most 4096 characters, the
    /// header <c>ES256</c>, <c>JWT</c> and a <c>kid</c> that is a signing key ID with no key hints, and exactly the claims
    /// <c>iss</c> (<c>orvano</c>), <c>aud</c>, <c>sub</c>, <c>sid</c>, <c>iat</c> and <c>exp</c>, plus optionally
    /// <c>labels</c> (an array of strings, spec 0027), with an <c>iat</c> at most 60 seconds in the future. Orvano never
    /// acts on the <c>labels</c> claim: it reads labels fresh with the session.
    /// </summary>
    public static bool TryParse(string? token, DateTimeOffset now, [NotNullWhen(true)] out AccessTokenClaims? claims)
    {
        claims = null;
        if (string.IsNullOrEmpty(token) || token.Length > MaxLength)
        {
            return false;
        }

        var parts = token.Split('.');
        if (parts.Length != 3 || parts.Any(p => p.Length == 0) || parts.Any(p => !IsBase64Url(p)))
        {
            return false;
        }

        try
        {
            using var header = JsonText.Parse(Base64Url.DecodeFromChars(parts[0]));
            using var payload = JsonText.Parse(Base64Url.DecodeFromChars(parts[1]));
            var h = header.RootElement;
            var p = payload.RootElement;
            if (h.ValueKind != JsonValueKind.Object || p.ValueKind != JsonValueKind.Object
                || Text(h, "alg") != "ES256" || Text(h, "typ") != "JWT"
                || !SigningKeyId.TryParse(Text(h, "kid"), null, out var kid)
                || RefusedHeaders.Any(name => h.TryGetProperty(name, out _)))
            {
                return false;
            }

            var names = p.EnumerateObject().Select(property => property.Name).Where(name => name != LabelsClaim).ToList();
            if (names.Count != Claims.Count || names.Distinct(StringComparer.Ordinal).Count() != names.Count || !names.All(Claims.Contains)
                || !LabelsWellFormed(p)
                || Text(p, "iss") != AccessTokenIssuer.Issuer
                || !ProjectId.TryParse(Text(p, "aud"), null, out var aud)
                || !UserId.TryParse(Text(p, "sub"), null, out var sub)
                || !UserSessionId.TryParse(Text(p, "sid"), null, out var sid)
                || Seconds(p, "iat") is not { } iat || Seconds(p, "exp") is not { } exp)
            {
                return false;
            }

            var issuedAt = DateTimeOffset.FromUnixTimeSeconds(iat);
            if (issuedAt > now + MaxFutureIssuedAt)
            {
                return false;
            }

            claims = new AccessTokenClaims(token, kid, aud, sub, sid, issuedAt, DateTimeOffset.FromUnixTimeSeconds(exp));
            return true;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    /// <summary>Checks the signature, issuer, audience and expiry with this key only. No leeway: Orvano issued it and reads one clock.</summary>
    public static async Task<bool> VerifyAsync(AccessTokenClaims claims, SecurityKey key, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(claims);
        var parameters = new TokenValidationParameters
        {
            ValidIssuer = AccessTokenIssuer.Issuer,
            ValidAudience = claims.ProjectId.ToString(),
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            IssuerSigningKey = key,
            TryAllIssuerSigningKeys = false,
            ClockSkew = TimeSpan.Zero,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidateLifetime = true,
            LifetimeValidator = (_, expires, _, _) => expires is { } e && e > now.UtcDateTime,
        };
        var result = await Handler.ValidateTokenAsync(claims.Token, parameters).ConfigureAwait(false);
        return result.IsValid;
    }

    private static bool LabelsWellFormed(JsonElement payload)
    {
        var count = 0;
        foreach (var property in payload.EnumerateObject())
        {
            if (property.Name != LabelsClaim)
            {
                continue;
            }

            count++;
            if (property.Value.ValueKind != JsonValueKind.Array || property.Value.EnumerateArray().Any(label => label.ValueKind != JsonValueKind.String))
            {
                return false;
            }
        }

        return count <= 1;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Seconds(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds)
            && seconds is >= 0 and <= 253_402_300_799 ? seconds : null;

    private static bool IsBase64Url(string part)
    {
        foreach (var c in part)
        {
            if (!(c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }
}
