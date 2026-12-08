using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The access token's form, its verification from the JWKS, and each refusal (spec 0016, AC-3, AC-5).</summary>
public sealed class AccessTokenTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_token_has_the_es256_header_and_exactly_seven_claims_and_verifies_with_the_jwks_key_in_a_standard_library()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);

        var parts = user.AccessToken.Split('.');
        Assert.Equal(3, parts.Length);
        var header = JsonNode.Parse(Base64Url.DecodeFromChars(parts[0]))!.AsObject();
        var claims = JsonNode.Parse(Base64Url.DecodeFromChars(parts[1]))!.AsObject();
        Assert.Equal(["alg", "kid", "typ"], header.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal("ES256", (string?)header["alg"]);
        Assert.Equal("JWT", (string?)header["typ"]);
        var kid = (string)header["kid"]!;
        Assert.StartsWith("sgk_", kid, StringComparison.Ordinal);
        Assert.Equal(["aud", "exp", "iat", "iss", "labels", "sid", "sub"], claims.Select(p => p.Key).Order(StringComparer.Ordinal));
        // Spec 0027, AC-11: the labels claim sits between sid and iat, an empty array for a user with none.
        Assert.Equal(["iss", "aud", "sub", "sid", "labels", "iat", "exp"], claims.Select(p => p.Key));
        Assert.Empty(claims["labels"]!.AsArray());
        Assert.Equal("orvano", (string?)claims["iss"]);
        Assert.Equal(project, (string?)claims["aud"]);
        Assert.Equal(user.UserId, (string?)claims["sub"]);
        Assert.Equal(user.SessionId, (string?)claims["sid"]);
        Assert.Equal((long)claims["iat"]! + 900, (long)claims["exp"]!);

        // Verify with the public key from the JWKS answer, through the library's own JsonWebKey path.
        var jwks = await AuthTestSupport.JsonAsync(await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/v1/auth/projects/{project}/jwks"), Cancel), HttpStatusCode.OK, Cancel);
        var jwk = new JsonWebKey(Assert.Single(jwks.GetProperty("keys").EnumerateArray()).GetRawText());
        Assert.Equal(kid, jwk.Kid);
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(user.AccessToken, new TokenValidationParameters
        {
            ValidIssuer = "orvano",
            ValidAudience = project,
            IssuerSigningKey = jwk,
            ValidAlgorithms = ["ES256"],
        });
        Assert.True(result.IsValid, result.Exception?.ToString());
    }

    [Fact]
    public async Task Every_forged_or_damaged_token_is_refused_as_token_invalid_with_the_challenge_and_the_handler_does_not_run()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var (kid, signer) = await SignerAsync(host, owner, project);
        using var _s = signer;
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        JsonObject Claims() => new() { ["iss"] = "orvano", ["aud"] = project, ["sub"] = user.UserId, ["sid"] = user.SessionId, ["iat"] = now, ["exp"] = now + 900 };
        JsonObject Header() => new() { ["alg"] = "ES256", ["kid"] = kid, ["typ"] = "JWT" };

        // The forging helper is right: a token it signs with the real key and the right claims works.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", Es256(Header(), Claims(), signer), project), Cancel)).StatusCode);

        var hmac = Header();
        hmac["alg"] = "HS256";
        var withJku = Header();
        withJku["jku"] = "https://attacker.example.com/jwks";
        var noneHeader = Header();
        noneHeader["alg"] = "none";
        var otherKid = Header();
        otherKid["kid"] = SigningKeyId.New().ToString();
        var wrongIss = Claims();
        wrongIss["iss"] = "someone";
        var wrongAud = Claims();
        wrongAud["aud"] = ProjectId.New().ToString();
        var future = Claims();
        future["iat"] = now + 120;
        var extra = Claims();
        extra["role"] = "admin";
        var labelsText = Claims();
        labelsText["labels"] = "admin";
        var labelsNumbers = Claims();
        labelsNumbers["labels"] = new JsonArray(1, 2);
        var damaged = user.AccessToken[..^4] + (user.AccessToken[^4] == 'A' ? "BBBB" : "AAAA");
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        string[] forged =
        [
            "not-a-token",
            Encode(noneHeader) + "." + Encode(Claims()) + ".",
            Encode(hmac) + "." + Encode(Claims()) + "." + Base64Url.EncodeToString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("secret"), Encoding.UTF8.GetBytes(Encode(hmac) + "." + Encode(Claims())))),
            Es256(withJku, Claims(), signer),
            Es256(otherKid, Claims(), signer),
            Es256(Header(), wrongIss, signer),
            Es256(Header(), wrongAud, signer),
            Es256(Header(), future, signer),
            Es256(Header(), extra, signer),
            Es256(Header(), labelsText, signer),
            Es256(Header(), labelsNumbers, signer),
            Es256(Header(), Claims(), stranger),
            damaged,
        ];

        foreach (var token in forged)
        {
            var response = await client.SendAsync(WithUser(HttpMethod.Get, "/v1/test/users/whoami", token, project), Cancel);
            await ApiTestHost.ProblemAsync(response, HttpStatusCode.Unauthorized, "auth.token_invalid");
            Assert.Contains("error=\"invalid_token\"", response.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_token_past_its_exp_is_expired_and_a_token_naming_another_user_than_its_session_is_ended()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var other = await client.CreateUserIdAsync(key, project, Cancel);
        var (kid, signer) = await SignerAsync(host, owner, project);
        using var _s = signer;
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var swapped = Es256(new JsonObject { ["alg"] = "ES256", ["kid"] = kid, ["typ"] = "JWT" },
            new JsonObject { ["iss"] = "orvano", ["aud"] = project, ["sub"] = other, ["sid"] = user.SessionId, ["iat"] = now, ["exp"] = now + 900 }, signer);
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", swapped, project), Cancel), HttpStatusCode.Unauthorized, "auth.session_ended");

        clock.Advance(TimeSpan.FromMinutes(15));
        var expired = await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", user.AccessToken, project), Cancel);
        var problem = await ApiTestHost.ProblemAsync(expired, HttpStatusCode.Unauthorized, "auth.token_expired");
        Assert.Contains(DateTimeOffset.FromUnixTimeSeconds(now + 900).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
            problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Contains("error=\"invalid_token\"", expired.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_anonymous_endpoint_never_reads_the_token()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/test/keys/open", "garbage.token.here", project), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, $"/v1/auth/projects/{project}/jwks", "garbage.token.here", null), Cancel)).StatusCode);
    }

    /// <summary>The project's current signing key, opened from its row the way the signer does.</summary>
    internal static async Task<(string Kid, ECDsa Signer)> SignerAsync(OrvanoAppFactory host, string owner, string project)
    {
        await using var connection = new NpgsqlConnection(owner);
        await connection.OpenAsync(Cancel);
        await using var command = new NpgsqlCommand("SELECT core.typeid('sgk', id), private_key FROM auth.signing_keys WHERE core.typeid('prj', project_id) = $1 AND retires_at IS NULL", connection);
        command.Parameters.AddWithValue(project);
        await using var reader = await command.ExecuteReaderAsync(Cancel);
        Assert.True(await reader.ReadAsync(Cancel));
        var kid = reader.GetString(0);
        var pkcs8 = await host.UnprotectAsync(SecretScope.ForProject(ProjectId.Parse(project, null)), (byte[])reader[1], context: kid, purpose: SigningKeyJobs.Purpose);
        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(pkcs8), out _);
        return (kid, key);
    }

    internal static string Encode(JsonObject part) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(part.ToJsonString()));

    internal static string Es256(JsonObject header, JsonObject claims, ECDsa key)
    {
        var input = Encode(header) + "." + Encode(claims);
        return input + "." + Base64Url.EncodeToString(key.SignData(Encoding.UTF8.GetBytes(input), HashAlgorithmName.SHA256));
    }
}
