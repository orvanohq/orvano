using System.Net;
using Orvano.OidcStub;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.OAuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Where Google and Apple send the browser back (spec 0022, AC-5, AC-6).</summary>
public sealed class OAuthCallbackTests(PostgresFixture postgres, OidcStubFixture oidc) : IClassFixture<PostgresFixture>, IClassFixture<OidcStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("google")]
    [InlineData("apple")]
    public async Task An_approved_sign_in_sends_the_browser_to_the_app_with_a_one_time_code_and_stores_the_claims(string provider)
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        var url = await client.StartOAuthAsync(project, provider, Pkce.New(), Cancel);

        var callback = stub.Approve(url);
        Assert.Equal(provider == "apple" ? "POST" : "GET", callback.Method);
        using var response = await client.CallbackAsync(callback, Cancel);

        var query = RedirectQuery(response);
        Assert.Equal("oauth", query["orvano_action"]);
        Assert.Matches("^ore_[0-9a-z]{48}$", query["orvano_token"]);
        Assert.Equal("from=email", new Uri(response.Headers.Location!.ToString()).Query.TrimStart('?').Split('&')[0]);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal([$"{stub.Account.Subject}|{stub.Account.Email}|true|Ada Lovelace"], await ColumnAsync(owner,
            "SELECT subject || '|' || email || '|' || email_verified || '|' || name FROM auth.oauth_flows WHERE code_hash = $1", Cancel, UserTestSupport.Sha256(query["orvano_token"])));
        Assert.Equal(provider == "google", stub.LastTokenRequest!.ContainsKey("code_verifier"));
    }

    [Fact]
    public async Task A_second_callback_for_the_same_state_is_refused_and_leaves_the_authorized_flow()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        var callback = stub.Approve(await client.StartOAuthAsync(project, "google", Pkce.New(), Cancel));
        using (var first = await client.CallbackAsync(callback, Cancel))
        {
            RedirectQuery(first);
        }

        await ApiTestHost.ProblemAsync(await client.CallbackAsync(callback, Cancel), HttpStatusCode.BadRequest, "auth.oauth_state_invalid");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows WHERE code_hash IS NOT NULL", Cancel));
    }

    [Theory]
    [InlineData("/auth/oauth/google/callback?state=nope&code=x")]
    [InlineData("/auth/oauth/google/callback?code=x")]
    [InlineData("/auth/oauth/github/callback?state=ore_000000000000000000000000000000000000000000000000&code=x")]
    [InlineData("/auth/oauth/google/callback?state=ore_000000000000000000000000000000000000000000000000&code=x")]
    public async Task A_bad_or_unknown_state_answers_400_with_no_redirect(string path)
    {
        var stub = oidc.Reset();
        var (host, _, _) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();

        using var response = await client.GetAsync(path, Cancel);

        await ApiTestHost.ProblemAsync(response, HttpStatusCode.BadRequest, "auth.oauth_state_invalid");
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task A_state_for_the_other_provider_is_refused()
    {
        var stub = oidc.Reset();
        var (host, _, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        var callback = stub.Approve(await client.StartOAuthAsync(project, "google", Pkce.New(), Cancel));

        await ApiTestHost.ProblemAsync(await client.GetAsync(callback.Url.Replace("/google/", "/apple/", StringComparison.Ordinal), Cancel), HttpStatusCode.BadRequest, "auth.oauth_state_invalid");
    }

    [Fact]
    public async Task The_61st_bad_state_in_a_minute_is_limited()
    {
        var stub = oidc.Reset();
        var (host, _, _) = await StartWithOAuthAsync(postgres, stub, Cancel, configure: services => RejectionLimits.Pin(services, new ManualClock()));
        await using var _h = host;
        using var client = host.Client();

        for (var i = 0; i < 60; i++)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/auth/oauth/google/callback?state=bad", Cancel)).StatusCode);
        }

        using var limited = await client.GetAsync("/auth/oauth/google/callback?state=bad", Cancel);
        await ApiTestHost.ProblemAsync(limited, HttpStatusCode.TooManyRequests, "auth.token_lookups_limited");
        Assert.NotNull(limited.Headers.RetryAfter);
    }

    // Spec 0101, AC-1: a state is remembered from its start, so it passes a full limiter once, and a used one no more.
    [Fact]
    public async Task A_started_state_passes_a_full_limiter_and_a_used_one_does_not()
    {
        var stub = oidc.Reset();
        var (host, _, admin) = await StartWithOAuthAsync(postgres, stub, Cancel, configure: services => RejectionLimits.Pin(services, new ManualClock()));
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        var callback = stub.Approve(await client.StartOAuthAsync(project, "google", Pkce.New(), Cancel));
        for (var i = 0; i < 60; i++)
        {
            (await client.GetAsync("/auth/oauth/google/callback?state=bad", Cancel)).Dispose();
        }

        using (var first = await client.CallbackAsync(callback, Cancel))
        {
            RedirectQuery(first);
        }

        await ApiTestHost.ProblemAsync(await client.CallbackAsync(callback, Cancel), HttpStatusCode.BadRequest, "auth.oauth_state_invalid");
        await ApiTestHost.ProblemAsync(await client.CallbackAsync(callback, Cancel), HttpStatusCode.TooManyRequests, "auth.token_lookups_limited");
    }

    [Theory]
    [InlineData("google")]
    [InlineData("apple")]
    public async Task A_cancel_at_the_provider_sends_the_browser_back_with_the_error_and_deletes_the_flow(string provider)
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);

        using var response = await client.CallbackAsync(stub.Approve(await client.StartOAuthAsync(project, provider, Pkce.New(), Cancel), cancel: true), Cancel);

        var query = RedirectQuery(response);
        Assert.Equal("auth.oauth_cancelled", query["orvano_error"]);
        Assert.False(query.ContainsKey("orvano_token"));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel));
    }

    [Theory]
    [InlineData(StubFault.TokenEndpointError, "auth.oauth_failed")]
    [InlineData(StubFault.WrongSignature, "auth.oauth_failed")]
    [InlineData(StubFault.WrongIssuer, "auth.oauth_failed")]
    [InlineData(StubFault.WrongAudience, "auth.oauth_failed")]
    [InlineData(StubFault.Expired, "auth.oauth_failed")]
    [InlineData(StubFault.WrongNonce, "auth.oauth_failed")]
    [InlineData(StubFault.NoNonce, "auth.oauth_failed")]
    [InlineData(StubFault.Hs256, "auth.oauth_failed")]
    [InlineData(StubFault.AlgNone, "auth.oauth_failed")]
    [InlineData(StubFault.Hang, "auth.oauth_provider_unavailable")]
    [InlineData(StubFault.StalledBody, "auth.oauth_provider_unavailable")]
    [InlineData(StubFault.TokenEndpointLimited, "auth.oauth_provider_unavailable")]
    [InlineData(StubFault.TokenEndpointDown, "auth.oauth_provider_unavailable")]
    public async Task A_provider_answer_that_cannot_be_used_sends_the_browser_back_with_the_error(StubFault fault, string error)
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        var callback = stub.Approve(await client.StartOAuthAsync(project, "google", Pkce.New(), Cancel));
        stub.Fault = fault;

        // Auth:OAuth:Timeout is 2 seconds here; the wait only bounds a callback that never ends.
        using var response = await client.CallbackAsync(callback, Cancel).WaitAsync(TimeSpan.FromSeconds(20), Cancel);

        Assert.Equal(error, RedirectQuery(response)["orvano_error"]);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel));
    }

    [Fact]
    public async Task The_first_sign_in_after_the_provider_rotated_its_key_works()
    {
        var stub = oidc.Reset();
        var (host, _, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        await client.AuthorizeAsync(stub, project, "google", Pkce.New(), Cancel);

        stub.RotateSigningKey();

        // AuthorizeAsync checks that the browser comes back with a one time code.
        await client.AuthorizeAsync(stub, project, "google", Pkce.New(), Cancel);
    }

    [Fact]
    public async Task Two_apple_exchanges_in_a_row_each_sign_a_fresh_client_secret()
    {
        // The Apple key is imported and disposed per exchange; a cached signature provider once held the dead key.
        var stub = oidc.Reset();
        var (host, _, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);

        for (var i = 0; i < 2; i++)
        {
            using var response = await client.CallbackAsync(stub.Approve(await client.StartOAuthAsync(project, "apple", Pkce.New(), Cancel)), Cancel);
            Assert.True(RedirectQuery(response).ContainsKey("orvano_token"));
        }
    }

    [Fact]
    public async Task Apple_may_leave_the_nonce_out()
    {
        var stub = oidc.Reset();
        var (host, _, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        var callback = stub.Approve(await client.StartOAuthAsync(project, "apple", Pkce.New(), Cancel));
        stub.Fault = StubFault.NoNonce;

        using var response = await client.CallbackAsync(callback, Cancel);

        Assert.True(RedirectQuery(response).ContainsKey("orvano_token"));
    }

    [Fact]
    public async Task A_provider_turned_off_after_the_start_sends_the_browser_back_with_the_error()
    {
        var stub = oidc.Reset();
        var (host, _, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        var callback = stub.Approve(await client.StartOAuthAsync(project, "google", Pkce.New(), Cancel));
        await JsonAsync(await client.SendAsync(SaveGoogle(stub, admin, project, new { enabled = false }), Cancel), HttpStatusCode.OK, Cancel);
        var before = stub.TokenRequests;

        using var response = await client.CallbackAsync(callback, Cancel);

        Assert.Equal("auth.oauth_provider_disabled", RedirectQuery(response)["orvano_error"]);
        Assert.Equal(before, stub.TokenRequests);
    }
}
