using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Orvano.OidcStub;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.OAuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Starting a Google or Apple sign in (spec 0022, AC-3, AC-4).</summary>
public sealed class OAuthStartTests(PostgresFixture postgres, OidcStubFixture oidc) : IClassFixture<PostgresFixture>, IClassFixture<OidcStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Starts_count_against_oauth_start_per_ip_for_both_providers_after_validation()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel, new Dictionary<string, string>
        {
            ["Auth:Limits:Enabled"] = "true",
            ["Auth:Limits:Defaults:OAuthStartPerIp:Max"] = "2",
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);

        // A refused validation counts nothing; Google and Apple share the budget.
        await ApiTestHost.ProblemAsync(await client.SendAsync(Start(project, "google", Pkce.New(), "https://evil.example.com/", peer: "10.8.0.1"), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        await JsonAsync(await client.SendAsync(Start(project, "google", Pkce.New(), peer: "10.8.0.1"), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.SendAsync(Start(project, "apple", Pkce.New(), peer: "10.8.0.1"), Cancel), HttpStatusCode.OK, Cancel);
        var flows = await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Start(project, "google", Pkce.New(), peer: "10.8.0.1"), Cancel), HttpStatusCode.TooManyRequests, "auth.rate_limited");
        Assert.Equal(flows, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel));
        await JsonAsync(await client.SendAsync(Start(project, "google", Pkce.New(), peer: "10.8.0.2"), Cancel), HttpStatusCode.OK, Cancel);
    }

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

    [Fact]
    public async Task A_registered_app_scheme_is_a_redirect_and_the_callback_returns_to_it()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.CreatePlatformAsync(admin, project, "ios", "com.orvano.Example", Cancel, "iOS");
        await client.CreatePlatformAsync(admin, project, "android", "com.orvano.droid", Cancel, "Android");
        await client.CreatePlatformAsync(admin, project, "android", "com.orvano.under_score", Cancel, "Underscore");
        await client.SaveProvidersAsync(stub, admin, project, Cancel);

        // A registered ios identifier, compared lowercase, and a registered android one.
        foreach (var url in new[] { "com.orvano.example://auth", "COM.ORVANO.EXAMPLE://auth/done?x=1", "com.orvano.droid://auth" })
        {
            await JsonAsync(await client.SendAsync(Start(project, "google", Pkce.New(), url), Cancel), HttpStatusCode.OK, Cancel);
        }

        // An unregistered scheme, a package with '_', no host, and schemes no platform can have are refused.
        foreach (var url in new[] { "com.other.app://auth", "com.orvano.under_score://auth", "com.orvano.example:/auth", "com.orvano.example://", "javascript://auth", "intent://auth" })
        {
            var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(Start(project, "google", Pkce.New(), url), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Contains(problem.GetProperty("errors").EnumerateArray(), e => e.GetProperty("field").GetString() == "redirect_url");
        }

        // The callback sends the browser to the app scheme with the one time code.
        var pkce = Pkce.New();
        var start = await JsonAsync(await client.SendAsync(Start(project, "google", pkce, "com.orvano.example://auth"), Cancel), HttpStatusCode.OK, Cancel);
        using var back = await client.CallbackAsync(stub.Approve(start.GetProperty("authorization_url").GetString()!), Cancel);
        Assert.Equal(HttpStatusCode.SeeOther, back.StatusCode);
        var location = back.Headers.Location!.ToString();
        Assert.StartsWith("com.orvano.example://auth/?", location, StringComparison.Ordinal);
        Assert.Contains("orvano_action=oauth", location, StringComparison.Ordinal);
        var code = QueryHelpers.ParseQuery(new Uri(location).Query)["orvano_token"].ToString();
        var flows = await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel);
        await JsonAsync(await client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Equal(flows - 1, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel));
    }

    [Fact]
    public async Task A_flow_whose_app_scheme_platform_was_removed_answers_400_with_no_redirect()
    {
        var stub = oidc.Reset();
        var (host, _, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        var platform = await client.CreatePlatformAsync(admin, project, "ios", "com.orvano.example", Cancel, "iOS");
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        var start = await JsonAsync(await client.SendAsync(Start(project, "google", Pkce.New(), "com.orvano.example://auth"), Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/platforms/{platform.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);

        using var back = await client.CallbackAsync(stub.Approve(start.GetProperty("authorization_url").GetString()!), Cancel);
        Assert.Equal(HttpStatusCode.BadRequest, back.StatusCode);
        Assert.Null(back.Headers.Location);
    }
}
