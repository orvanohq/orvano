using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Orvano.OidcStub;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.OAuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Starting a Google or Apple sign in (spec 0022, AC-3, AC-4).</summary>
public sealed class OAuthStartTests(PostgresFixture postgres, OidcStubFixture oidc) : IClassFixture<PostgresFixture>, IClassFixture<OidcStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_google_start_answers_the_provider_address_with_every_parameter_and_stores_only_hashes()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        var pkce = Pkce.New();

        var body = await JsonAsync(await client.SendAsync(Start(project, "google", pkce), Cancel), HttpStatusCode.OK, Cancel);

        var url = new Uri(body.GetProperty("authorization_url").GetString()!);
        Assert.Equal($"{stub.Issuer(OidcStub.OidcStub.Google)}/authorize", url.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(url.Query);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal(stub.GoogleClientId, query["client_id"]);
        Assert.Equal("http://localhost/auth/oauth/google/callback", query["redirect_uri"]);
        Assert.Equal("openid email profile", query["scope"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.NotEqual(pkce.Challenge, query["code_challenge"].ToString());
        Assert.Matches("^ore_[0-9a-z]{48}$", query["state"].ToString());
        Assert.False(string.IsNullOrEmpty(query["nonce"]));
        Assert.True(body.GetProperty("expires_at").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(9));

        // Only the state's hash is stored, beside the app's challenge; no code yet.
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows WHERE state_hash = $1 AND code_challenge = $2 AND code_hash IS NULL AND create_user",
            Cancel, Sha256(query["state"]!), pkce.Challenge));
        Assert.Equal(0L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM auth.oauth_flows WHERE row_to_json(oauth_flows)::text LIKE '%{query["state"]}%'", Cancel));
    }

    [Fact]
    public async Task An_apple_start_asks_for_a_form_post_with_the_name_and_email_scopes_and_no_pkce()
    {
        var stub = oidc.Reset();
        var (host, _, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);

        var url = new Uri(await client.StartOAuthAsync(project, "apple", Pkce.New(), Cancel, createUser: false));

        var query = QueryHelpers.ParseQuery(url.Query);
        Assert.Equal("form_post", query["response_mode"]);
        Assert.Equal("name email", query["scope"]);
        Assert.Equal(stub.AppleClientId, query["client_id"]);
        Assert.False(query.ContainsKey("code_challenge"));
        Assert.False(string.IsNullOrEmpty(query["nonce"]));
    }

    [Fact]
    public async Task A_provider_not_saved_or_turned_off_answers_409()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Start(project, "google", Pkce.New()), Cancel), HttpStatusCode.Conflict, "auth.oauth_provider_disabled");
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        await JsonAsync(await client.SendAsync(SaveApple(stub, admin, project, new { enabled = false }), Cancel), HttpStatusCode.OK, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Start(project, "apple", Pkce.New()), Cancel), HttpStatusCode.Conflict, "auth.oauth_provider_disabled");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel));
    }

    [Theory]
    [InlineData("https://elsewhere.example.com/callback", "short-challenge", null, "redirect_url")]
    [InlineData(AppUrl, "short-challenge", null, "code_challenge")]
    [InlineData(AppUrl, null, "plain", "code_challenge_method")]
    [InlineData("http://shop.example.com/callback", null, null, "redirect_url")]
    public async Task A_bad_start_is_refused_by_field(string redirectUrl, string? challenge, string? method, string field)
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.CreatePlatformAsync(admin, project, "web", "http://shop.example.com", Cancel, "Shop");
        await client.SaveProvidersAsync(stub, admin, project, Cancel);

        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/oauth/google", project,
            new { redirect_url = redirectUrl, code_challenge = challenge ?? Pkce.New().Challenge, code_challenge_method = method }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");

        var error = problem.GetProperty("errors").EnumerateArray().First(e => e.GetProperty("field").GetString() == field);
        if (redirectUrl.StartsWith("http://", StringComparison.Ordinal))
        {
            Assert.Equal("insecure_origin", error.GetProperty("code").GetString());
        }

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel));
    }

    [Fact]
    public async Task A_loopback_page_may_use_http_while_you_develop()
    {
        var stub = oidc.Reset();
        var (host, _, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.CreatePlatformAsync(admin, project, "web", "http://localhost:3000", Cancel, "Dev");
        await client.CreatePlatformAsync(admin, project, "web", "http://app.localhost", Cancel, "Dev name");
        await client.SaveProvidersAsync(stub, admin, project, Cancel);

        await JsonAsync(await client.SendAsync(Start(project, "google", Pkce.New(), "http://localhost:3000/auth"), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.SendAsync(Start(project, "google", Pkce.New(), "http://app.localhost/auth"), Cancel), HttpStatusCode.OK, Cancel);
    }

    [Fact]
    public async Task Discovery_down_answers_503_with_retry_after_and_stores_nothing()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        stub.Fault = StubFault.DiscoveryDown;

        using var response = await client.SendAsync(Start(project, "google", Pkce.New()), Cancel);

        await ApiTestHost.ProblemAsync(response, HttpStatusCode.ServiceUnavailable, "auth.oauth_provider_unavailable");
        Assert.Equal("30", response.Headers.RetryAfter?.ToString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel));
    }

    [Fact]
    public async Task A_dry_run_answers_no_address_and_stores_nothing()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        using var request = Start(project, "google", Pkce.New());
        request.Headers.Add("Orvano-Dry-Run", "true");

        var body = await DryRunResultAsync(await client.SendAsync(request, Cancel), 200, Cancel);

        Assert.Equal(JsonValueKind.Null, body.GetProperty("authorization_url").ValueKind);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel));
    }
}
