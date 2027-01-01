using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Orvano.OidcStub;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>One OIDC stub per test class (spec 0022). Tests in a class run one at a time, so they may set its account and fault.</summary>
public sealed class OidcStubFixture : IAsyncLifetime
{
    private OidcStub.OidcStub? _stub;

    public OidcStub.OidcStub Stub => _stub ?? throw new InvalidOperationException("The stub has not started.");

    public async ValueTask InitializeAsync() => _stub = await OidcStub.OidcStub.StartAsync();

    public async ValueTask DisposeAsync()
    {
        if (_stub is not null)
        {
            await _stub.DisposeAsync();
        }
    }

    /// <summary>Puts the stub back to a well behaved provider signing in as a fresh account.</summary>
    public OidcStub.OidcStub Reset(StubAccount? account = null)
    {
        Stub.Fault = StubFault.None;
        Stub.TokenHold = null;
        Stub.Clock = TimeProvider.System;
        Stub.Account = account ?? OAuthTestSupport.NewAccount();
        return Stub;
    }
}

/// <summary>A PKCE verifier and its S256 challenge, as an app's page makes them.</summary>
public sealed record Pkce(string Verifier, string Challenge)
{
    public static Pkce New()
    {
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        return new Pkce(verifier, WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }
}

/// <summary>Helpers for the Google and Apple sign in tests (spec 0022).</summary>
public static class OAuthTestSupport
{
    /// <summary>The app page a sign in ends on; its origin is the project's web platform.</summary>
    public const string AppUrl = EmailLinkTestSupport.AppUrl;

    /// <summary>The host settings that point both providers at the stub, with a short exchange timeout.</summary>
    public static Dictionary<string, string> Settings(OidcStub.OidcStub stub, IReadOnlyDictionary<string, string>? more = null)
    {
        var settings = new Dictionary<string, string>
        {
            ["Auth:OAuth:Google:DiscoveryUrl"] = stub.DiscoveryUrl(OidcStub.OidcStub.Google),
            ["Auth:OAuth:Apple:DiscoveryUrl"] = stub.DiscoveryUrl(OidcStub.OidcStub.Apple),
            ["Auth:OAuth:Timeout"] = "00:00:02",
        };
        foreach (var (key, value) in more ?? new Dictionary<string, string>())
        {
            settings[key] = value;
        }

        return settings;
    }

    /// <summary>A new stub account with a verified email of its own.</summary>
    public static StubAccount NewAccount(bool verified = true, string? email = null) =>
        new($"sub-{Guid.NewGuid():N}", email ?? EmailLinkTestSupport.NewEmail(), verified, "Ada Lovelace");

    /// <summary>A host with the key and user probes and both providers pointed at the stub.</summary>
    public static Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartWithOAuthAsync(PostgresFixture postgres, OidcStub.OidcStub stub,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? more = null, Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? configure = null) =>
        ProjectTestSupport.StartAsync(postgres, cancellationToken, Settings(stub, more), services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            configure?.Invoke(services);
        });

    /// <summary>A project with a server key and the web platform of <see cref="AppUrl"/>.</summary>
    public static async Task<(string Project, string Key)> OAuthProjectAsync(this HttpClient client, TestSession admin, CancellationToken cancellationToken, string name = "Store") =>
        await client.LinkProjectAsync(admin, null, cancellationToken, name);

    /// <summary>The <c>PATCH</c> that saves the stub's Google client.</summary>
    public static HttpRequestMessage SaveGoogle(OidcStub.OidcStub stub, TestSession admin, string project, object? body = null) =>
        InProject(HttpMethod.Patch, "/v1/oauth_providers/google", admin, project, body ?? new { client_id = stub.GoogleClientId, client_secret = stub.GoogleClientSecret });

    /// <summary>The <c>PATCH</c> that saves the stub's Apple client.</summary>
    public static HttpRequestMessage SaveApple(OidcStub.OidcStub stub, TestSession admin, string project, object? body = null) =>
        InProject(HttpMethod.Patch, "/v1/oauth_providers/apple", admin, project, body ?? new
        {
            client_id = stub.AppleClientId,
            apple_team_id = stub.AppleTeamId,
            apple_key_id = stub.AppleKeyId,
            apple_private_key = stub.ApplePrivateKeyPem,
        });

    /// <summary>Saves both of the stub's clients in the project.</summary>
    public static async Task SaveProvidersAsync(this HttpClient client, OidcStub.OidcStub stub, TestSession admin, string project, CancellationToken cancellationToken)
    {
        await JsonAsync(await client.SendAsync(SaveGoogle(stub, admin, project), cancellationToken), HttpStatusCode.OK, cancellationToken);
        await JsonAsync(await client.SendAsync(SaveApple(stub, admin, project), cancellationToken), HttpStatusCode.OK, cancellationToken);
    }

    /// <summary>A start request, anonymous with the project header.</summary>
    public static HttpRequestMessage Start(string project, string provider, Pkce pkce, string redirectUrl = AppUrl, object? createUser = null, string? peer = null) =>
        Anonymous(HttpMethod.Post, $"/v1/auth/oauth/{provider}", project, createUser is null
            ? new { redirect_url = redirectUrl, code_challenge = pkce.Challenge }
            : new { redirect_url = redirectUrl, code_challenge = pkce.Challenge, create_user = createUser }, peer);

    /// <summary>Starts a sign in and answers the provider's address.</summary>
    public static async Task<string> StartOAuthAsync(this HttpClient client, string project, string provider, Pkce pkce, CancellationToken cancellationToken, object? createUser = null) =>
        (await JsonAsync(await client.SendAsync(Start(project, provider, pkce, createUser: createUser), cancellationToken), HttpStatusCode.OK, cancellationToken))
            .GetProperty("authorization_url").GetString()!;

    /// <summary>Sends the stub's callback to the host as the browser would, with no redirect followed.</summary>
    public static async Task<HttpResponseMessage> CallbackAsync(this HttpClient client, StubCallback callback, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(new HttpMethod(callback.Method), callback.Url);
        if (callback.Method == HttpMethod.Post.Method)
        {
            request.Content = new FormUrlEncodedContent(callback.Form);
        }

        return await client.SendAsync(request, cancellationToken);
    }

    /// <summary>The query of a <c>303</c> back to the app.</summary>
    public static Dictionary<string, string> RedirectQuery(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.StartsWith("https://app.example.com/auth/callback?", location.ToString(), StringComparison.Ordinal);
        return QueryHelpers.ParseQuery(location.Query).ToDictionary(p => p.Key, p => p.Value.ToString(), StringComparer.Ordinal);
    }

    /// <summary>Runs start, the stub's approval and the callback, and answers the one time code the app's page gets.</summary>
    public static async Task<string> AuthorizeAsync(this HttpClient client, OidcStub.OidcStub stub, string project, string provider, Pkce pkce, CancellationToken cancellationToken,
        object? createUser = null)
    {
        var url = await client.StartOAuthAsync(project, provider, pkce, cancellationToken, createUser);
        using var response = await client.CallbackAsync(stub.Approve(url), cancellationToken);
        var query = RedirectQuery(response);
        Assert.Equal("oauth", query["orvano_action"]);
        return query["orvano_token"];
    }

    /// <summary>The sign in request.</summary>
    public static HttpRequestMessage OAuthSignIn(string project, string code, string verifier, string? peer = null) =>
        Anonymous(HttpMethod.Post, "/v1/auth/oauth/sign_in", project, new { code, code_verifier = verifier }, peer);

    /// <summary>The whole sign in through the stub, answering the token body.</summary>
    public static async Task<JsonElement> SignInWithOAuthAsync(this HttpClient client, OidcStub.OidcStub stub, string project, string provider, CancellationToken cancellationToken,
        object? createUser = null)
    {
        var pkce = Pkce.New();
        var code = await client.AuthorizeAsync(stub, project, provider, pkce, cancellationToken, createUser);
        return await JsonAsync(await client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), cancellationToken), HttpStatusCode.Created, cancellationToken);
    }

    /// <summary>The app scheme of spec 0025's tests: the identifier of the project's ios and android platforms.</summary>
    public const string AppScheme = "com.orvano.example";

    /// <summary>A raw nonce as the Flutter package makes one: 32 random bytes, base64url without padding (43 characters).</summary>
    public static string NewNonce() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    /// <summary>The value a sign in sheet is given for <paramref name="nonce"/>: the lowercase hex of its SHA-256.</summary>
    public static string NonceHash(string nonce) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nonce)));

    /// <summary>A native ID token from the stub for <paramref name="audience"/> (the provider's client ID when absent), and its raw nonce.</summary>
    public static (string IdToken, string Nonce) NativeToken(OidcStub.OidcStub stub, string provider, string? audience = null, StubAccount? account = null,
        TimeSpan? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(stub);
        var nonce = NewNonce();
        var aud = audience ?? (provider == OidcStub.OidcStub.Google ? stub.GoogleClientId : stub.AppleClientId);
        return (stub.IssueIdToken(provider, aud, NonceHash(nonce), account, lifetime), nonce);
    }

    /// <summary>The native sign in request (spec 0025), anonymous with the project header.</summary>
    public static HttpRequestMessage IdTokenSignIn(string project, string provider, string idToken, string nonce, string? name = null, object? createUser = null,
        string? peer = null)
    {
        var body = new Dictionary<string, object?> { ["id_token"] = idToken, ["nonce"] = nonce };
        if (name is not null)
        {
            body["name"] = name;
        }

        if (createUser is not null)
        {
            body["create_user"] = createUser;
        }

        return Anonymous(HttpMethod.Post, $"/v1/auth/oauth/{provider}/id_token", project, body, peer);
    }

    /// <summary>Signs in with a fresh stub minted token and answers the token body.</summary>
    public static async Task<JsonElement> SignInWithIdTokenAsync(this HttpClient client, OidcStub.OidcStub stub, string project, string provider,
        CancellationToken cancellationToken, string? audience = null)
    {
        var (idToken, nonce) = NativeToken(stub, provider, audience);
        return await JsonAsync(await client.SendAsync(IdTokenSignIn(project, provider, idToken, nonce), cancellationToken), HttpStatusCode.Created, cancellationToken);
    }

    /// <summary>The handler's answer inside a dry run's envelope, after checking the status it would have had.</summary>
    public static async Task<JsonElement> DryRunResultAsync(HttpResponseMessage response, int status, CancellationToken cancellationToken)
    {
        var envelope = await AuthTestSupport.JsonAsync(response, HttpStatusCode.OK, cancellationToken);
        Assert.True(envelope.GetProperty("dry_run").GetBoolean());
        Assert.Equal(status, envelope.GetProperty("status").GetInt32());
        return envelope.GetProperty("result");
    }
}
