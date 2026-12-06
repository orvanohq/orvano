using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.SigningKeys;

/// <summary>
/// A row of <c>auth.signing_keys</c> (spec 0012): a project's ES256 key for signing tokens. The public half is a JWK;
/// the private half is stored only as <c>ISecretProtector</c> output under the project's data key, with the key's ID as
/// context. Its state comes from <see cref="RetiresAt"/> (spec 0016): empty is <c>current</c>, later than now is
/// <c>retiring</c>, not later than now is retired (refused, out of the JWKS, trimmed hourly). A project has at most one
/// current key.
/// </summary>
internal sealed class SigningKey
{
    public const string Es256 = "ES256";

    public SigningKeyId Id { get; set; }

    /// <summary>The project, by ID only: it lives in the Projects module.</summary>
    public ProjectId ProjectId { get; set; }

    public string Algorithm { get; set; } = Es256;

    /// <summary>The public key as a JWK: <c>kty</c>, <c>crv</c>, <c>x</c>, <c>y</c>, <c>kid</c>, <c>alg</c>, <c>use</c>.</summary>
    public string PublicJwk { get; set; } = "";

    /// <summary>The protected PKCS #8 private key. Never logged, never in an event, audit row or answer.</summary>
    public byte[] PrivateKey { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When a rotation set the key to retire, or <see langword="null"/> while it is current.</summary>
    public DateTimeOffset? RetiresAt { get; set; }

    /// <summary>At most this many keys current or retiring per project.</summary>
    public const int MaxLiveKeys = 5;

    /// <summary>The extra time a superseded key keeps verifying, past the access token lifetime.</summary>
    public static readonly TimeSpan Overlap = TimeSpan.FromMinutes(5);

    /// <summary><c>current</c>, <c>retiring</c>, or <see langword="null"/> once retired.</summary>
    public static string? StatusOf(DateTimeOffset? retiresAt, DateTimeOffset now) =>
        retiresAt is null ? "current" : retiresAt > now ? "retiring" : null;
}
