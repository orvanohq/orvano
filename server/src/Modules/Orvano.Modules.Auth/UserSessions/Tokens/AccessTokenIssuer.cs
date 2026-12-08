using System.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.UserSessions.Tokens;

/// <summary>A signed access token and when it expires.</summary>
/// <param name="Token">The compact JWS.</param>
/// <param name="ExpiresAt">Its <c>exp</c>, on a whole second.</param>
internal sealed record AccessToken(string Token, DateTimeOffset ExpiresAt);

/// <summary>
/// Signs access tokens (spec 0016, "Tokens and formats"): a compact JWS with the header <c>ES256</c>, the key's
/// <c>kid</c> and <c>JWT</c>, and exactly the claims <c>iss</c>, <c>aud</c>, <c>sub</c>, <c>sid</c>, <c>labels</c>
/// (spec 0027: the user's labels when the token was signed, sorted, <c>[]</c> when none), <c>iat</c> and <c>exp</c>, in that order.
/// </summary>
internal static class AccessTokenIssuer
{
    /// <summary>The constant <c>iss</c>.</summary>
    public const string Issuer = "orvano";

    private static readonly JsonWebTokenHandler Handler = new() { SetDefaultTimesOnTokenCreation = false };

    public static AccessToken Sign(ECDsa privateKey, SigningKeyId kid, ProjectId projectId, UserId userId, UserSessionId sessionId, IReadOnlyList<string> labels,
        DateTimeOffset now, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        ArgumentNullException.ThrowIfNull(labels);
        // Every label is a lowercase slug (UserLabels, ck_users_labels), so it needs no JSON escaping.
        if (!labels.All(Users.UserLabels.IsValid))
        {
            throw new ArgumentException("A label is not in the label format.", nameof(labels));
        }

        var claim = "[" + string.Join(',', labels.Select(label => $"\"{label}\"")) + "]";
        var issuedAt = now.ToUnixTimeSeconds();
        var expiresAt = issuedAt + (long)lifetime.TotalSeconds;
        var payload = $$"""{"iss":"{{Issuer}}","aud":"{{projectId}}","sub":"{{userId}}","sid":"{{sessionId}}","labels":{{claim}},"iat":{{issuedAt}},"exp":{{expiresAt}}}""";
        var credentials = new SigningCredentials(new ECDsaSecurityKey(privateKey) { KeyId = kid.ToString() }, SecurityAlgorithms.EcdsaSha256);
        var token = Handler.CreateToken(payload, credentials, new Dictionary<string, object> { ["typ"] = "JWT" });
        return new AccessToken(token, DateTimeOffset.FromUnixTimeSeconds(expiresAt));
    }
}
