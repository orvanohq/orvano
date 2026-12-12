// Request bodies are written inline so each call reads as the client sends it.
#pragma warning disable CA1861

using System.Net;
using System.Net.Http.Json;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AgentOAuthTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0063: the authorize checks in order, the request cookie and the registration and pending limits (AC-6 to AC-9).</summary>
public sealed class AgentOAuthAuthorizeTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Origin = OrvanoAppFactory.TestPublicUrl;
    private const string Console = Origin + "/console/authorize/";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-7, AC-8
    [Fact]
    public async Task Steps_one_to_six_answer_a_console_error_and_never_the_client()
    {
        var (host, owner, _) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var clientId = await client.RegisterAsync(Cancel);
        var (_, challenge) = Pkce();
        var good = AuthorizeUrl(clientId, challenge);

        async Task ExpectConsoleAsync(string url, string code, string? hostName = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (hostName is not null)
            {
                request.Headers.Host = hostName;
            }

            using var response = await client.SendAsync(request, Cancel);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal(Console + "#error=" + code, response.Headers.Location?.ToString());
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Null(HandleOf(response));
        }

        await ExpectConsoleAsync(good, "https_required", "orvano.example");
        await ExpectConsoleAsync(good + "&state=again", "invalid_request");
        await ExpectConsoleAsync(good + "&request=eyJ", "invalid_request");
        await ExpectConsoleAsync(good + "&request_uri=urn:x", "invalid_request");
        await ExpectConsoleAsync(AuthorizeUrl("oac_01m9nzsswmf15t6bx2hfn4998t", challenge), "invalid_client");
        await ExpectConsoleAsync(AuthorizeUrl("not-a-client", challenge), "invalid_client");
        await ExpectConsoleAsync(AuthorizeUrl(clientId, challenge).Replace("redirect_uri=", "x=", StringComparison.Ordinal), "invalid_redirect_uri");
        await ExpectConsoleAsync(AuthorizeUrl(clientId, challenge, redirectUri: "javascript:alert(1)"), "invalid_redirect_uri");
        await ExpectConsoleAsync(AuthorizeUrl(clientId, challenge, redirectUri: "https://evil.example/callback"), "invalid_redirect_uri");
        await ExpectConsoleAsync(AuthorizeUrl(clientId, challenge, redirectUri: "http://localhost:33418/callback"), "invalid_redirect_uri");

        // A CIMD client that cannot be read (no local switch here: a private address is refused).
        await ExpectConsoleAsync(AuthorizeUrl("https://127.0.0.1:1/client.json", challenge), "client_metadata_unavailable");

        // Nothing was written by a refusal.
        Assert.Empty(await ColumnAsync(owner, "SELECT 1::text FROM ai.oauth_requests", Cancel));
    }

    // covers: AC-8
    [Fact]
    public async Task From_step_seven_refusals_go_back_to_the_client_with_state_and_iss()
    {
        var (host, owner, _) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var clientId = await client.RegisterAsync(Cancel, redirectUri: "http://127.0.0.1/callback?app=1");
        var (_, challenge) = Pkce();
        const string Sent = "http://127.0.0.1:41000/callback?app=1";

        async Task<Dictionary<string, string>> ExpectBackAsync(string url, string error)
        {
            using var response = await client.GetAsync(url, Cancel);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            var location = response.Headers.Location!.ToString();
            Assert.StartsWith(Sent + "&", location, StringComparison.Ordinal);
            var answer = QueryOf(location);
            Assert.Equal(error, answer["error"]);
            Assert.Equal(Origin, answer["iss"]);
            Assert.False(string.IsNullOrEmpty(answer["error_description"]));
            Assert.Null(HandleOf(response));
            return answer;
        }

        var unsupported = await ExpectBackAsync(AuthorizeUrl(clientId, challenge, redirectUri: Sent).Replace("response_type=code", "response_type=token", StringComparison.Ordinal),
            "unsupported_response_type");
        Assert.Equal("s-1", unsupported["state"]);
        await ExpectBackAsync(AuthorizeUrl(clientId, challenge, redirectUri: Sent).Replace("code_challenge_method=S256", "code_challenge_method=plain", StringComparison.Ordinal), "invalid_request");
        await ExpectBackAsync(AuthorizeUrl(clientId, challenge, redirectUri: Sent).Replace("&code_challenge_method=S256", "", StringComparison.Ordinal), "invalid_request");
        await ExpectBackAsync(AuthorizeUrl(clientId, "short", redirectUri: Sent), "invalid_request");
        var badState = await ExpectBackAsync(AuthorizeUrl(clientId, challenge, state: "has space", redirectUri: Sent), "invalid_request");
        Assert.False(badState.ContainsKey("state"));
        await ExpectBackAsync(AuthorizeUrl(clientId, challenge, scope: new string('a', 1025), redirectUri: Sent), "invalid_scope");
        await ExpectBackAsync(AuthorizeUrl(clientId, challenge, redirectUri: Sent, resource: "https://other.example/mcp"), "invalid_target");
        await ExpectBackAsync(AuthorizeUrl(clientId, challenge, redirectUri: Sent, resource: Origin + "/v1"), "invalid_target");
        Assert.Empty(await ColumnAsync(owner, "SELECT 1::text FROM ai.oauth_requests", Cancel));
    }

    // covers: AC-8, AC-9
    [Fact]
    public async Task A_request_that_passes_is_stored_with_the_kept_scopes_and_bound_to_the_browser()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var clientId = await client.RegisterAsync(Cancel);
        var (_, challenge) = Pkce();

        var all = string.Join(' ', AgentScopes.All.Reverse().Append("openid").Append("offline_access").Append(AgentScopes.All[0]));
        using var request = new HttpRequestMessage(HttpMethod.Get, AuthorizeUrl(clientId, challenge, scope: all, resource: "HTTPS://ORVANO.TEST/") + "&prompt=consent&nonce=n");
        request.Headers.UserAgent.ParseAdd("Claude-Code/2.1");
        using var response = await client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(Console, response.Headers.Location?.ToString());
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var cookie = response.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(AuthCookie + "=", StringComparison.Ordinal));
        var attributes = cookie.Split(';').Skip(1).Select(a => a.Trim().ToLowerInvariant()).Order(StringComparer.Ordinal);
        Assert.Equal(["httponly", "max-age=600", "path=/", "samesite=lax", "secure"], attributes);
        var handle = HandleOf(response)!;
        Assert.DoesNotContain(handle, response.Headers.Location!.ToString(), StringComparison.Ordinal);

        Assert.Equal([$"{string.Join(",", AgentScopes.All)} {Origin}/mcp Claude-Code/2.1 pending"],
            await ColumnAsync(owner, "SELECT array_to_string(requested_scopes, ',') || ' ' || resource || ' ' || user_agent || ' ' || status FROM ai.oauth_requests", Cancel));

        // A second authorize in the same browser replaces the cookie.
        var second = await client.AuthorizeAsync(AuthorizeUrl(clientId, challenge), Cancel);
        Assert.NotEqual(handle, second);
        using var read = await client.SendAsync(Consent(HttpMethod.Get, "/v1/agent_authorization", admin, second), Cancel);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
    }

    // covers: AC-9
    [Fact]
    public async Task One_address_holds_ten_pending_requests_and_the_instance_evicts_its_oldest()
    {
        var (host, owner, _) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Ai:OAuth:MaxPending"] = "12" });
        await using var _h = host;
        using var client = host.Client();
        var clientId = await client.RegisterAsync(Cancel);
        var (_, challenge) = Pkce();

        async Task<HttpResponseMessage> FromAsync(string peer)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, AuthorizeUrl(clientId, challenge));
            request.Headers.Add(ApiTestHost.PeerHeader, peer);
            return await client.SendAsync(request, Cancel);
        }

        for (var i = 0; i < 10; i++)
        {
            using var ok = await FromAsync("203.0.113.5");
            Assert.Equal(Console, ok.Headers.Location?.ToString());
        }

        using (var refused = await FromAsync("203.0.113.5"))
        {
            Assert.Equal("temporarily_unavailable", QueryOf(refused.Headers.Location!.ToString())["error"]);
        }

        var oldest = (await ColumnAsync(owner, "SELECT encode(handle_hash, 'hex') FROM ai.oauth_requests ORDER BY created_at, handle_hash LIMIT 1", Cancel)).Single();
        for (var i = 0; i < 3; i++)
        {
            using var other = await FromAsync($"198.51.100.{i + 1}");
            Assert.Equal(Console, other.Headers.Location?.ToString());
        }

        Assert.Equal(["12"], await ColumnAsync(owner, "SELECT count(*)::text FROM ai.oauth_requests", Cancel));
        Assert.Empty(await ColumnAsync(owner, $"SELECT 1::text FROM ai.oauth_requests WHERE encode(handle_hash, 'hex') = '{oldest}'", Cancel));
    }

    // covers: AC-7
    [Fact]
    public async Task Registration_is_limited_per_address_and_by_the_unused_cap()
    {
        var (host, owner, _) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Ai:OAuth:Clients:MaxUnused"] = "100" });
        await using var _h = host;
        using var client = host.Client();

        async Task<HttpResponseMessage> RegisterFromAsync(string peer)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/register") { Content = JsonContent.Create(new { redirect_uris = new[] { RedirectUri } }) };
            request.Headers.Add(ApiTestHost.PeerHeader, peer);
            return await client.SendAsync(request, Cancel);
        }

        for (var i = 0; i < 20; i++)
        {
            using var ok = await RegisterFromAsync("2001:db8:1:2::" + (i + 1).ToString("x", System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        }

        using (var limited = await RegisterFromAsync("2001:db8:1:2:ffff::1"))
        {
            var body = await JsonAsync(limited, (HttpStatusCode)429, Cancel);
            Assert.Equal("temporarily_unavailable", body.GetProperty("error").GetString());
            Assert.NotNull(limited.Headers.RetryAfter);
        }

        using (var otherNetwork = await RegisterFromAsync("2001:db8:1:3::1"))
        {
            Assert.Equal(HttpStatusCode.Created, otherNetwork.StatusCode);
        }

        // At the unused cap a register evicts the oldest unused client over an hour old, then refuses when none is.
        await ExecuteAsync(owner, $"""
            INSERT INTO ai.oauth_clients (id, kind, client_id, name, redirect_uris, created_ip, created_at, updated_at)
            SELECT gen_random_uuid(), 'registered', 'oac_' || lpad(g::text, 26, '0'), 'Filler', ARRAY['{RedirectUri}'], '192.0.2.1', now() - interval '30 minutes', now()
            FROM generate_series(1, 79) g
            """, Cancel);
        Assert.Equal(["100"], await ColumnAsync(owner, "SELECT count(*)::text FROM ai.oauth_clients", Cancel));
        using (var full = await RegisterFromAsync("192.0.2.200"))
        {
            Assert.Equal((HttpStatusCode)429, full.StatusCode);
        }

        await ExecuteAsync(owner, "UPDATE ai.oauth_clients SET created_at = now() - interval '2 hours' WHERE client_id = 'oac_00000000000000000000000001'", Cancel);
        using (var evicts = await RegisterFromAsync("192.0.2.200"))
        {
            Assert.Equal(HttpStatusCode.Created, evicts.StatusCode);
        }

        Assert.Empty(await ColumnAsync(owner, "SELECT 1::text FROM ai.oauth_clients WHERE client_id = 'oac_00000000000000000000000001'", Cancel));
    }

    // covers: AC-7
    [Fact]
    public async Task Plain_http_to_a_public_host_is_refused_at_register_and_token()
    {
        var (host, _, _) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        foreach (var path in (string[])["/oauth/register", "/oauth/token"])
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { redirect_uris = new[] { RedirectUri } }) };
            request.Headers.Host = "orvano.example";
            using var response = await client.SendAsync(request, Cancel);
            var body = await JsonAsync(response, HttpStatusCode.BadRequest, Cancel);
            Assert.Equal("invalid_request", body.GetProperty("error").GetString());
            Assert.Equal("HTTPS is required.", body.GetProperty("error_description").GetString());
        }
    }
}
