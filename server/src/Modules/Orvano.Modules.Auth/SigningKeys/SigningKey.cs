using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.SigningKeys;

/// <summary>
/// A row of <c>auth.signing_keys</c> (spec 0012): a project's ES256 key for signing tokens. The public half is a JWK;
/// the private half is stored only as <c>ISecretProtector</c> output under the project's data key, with the key's ID as
/// context. One key per project until feature 18 designs rotation.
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
}
