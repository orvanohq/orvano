// Request bodies are written inline so each call reads as the client sends it.
#pragma warning disable CA1861

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using static Orvano.IntegrationTests.AgentOAuthTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0063: the token endpoint's checks in order, single use with the reuse revoke, and the approver's cap at exchange (AC-14 to AC-17).</summary>
public sealed class AgentOAuthTokenTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task<string> ErrorAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await JsonAsync(response, status, Cancel);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return body.GetProperty("error").GetString()!;
    }

    // covers: AC-15
    [Fact]
    public async Task The_form_grant_and_client_are_checked_before_any_code_lookup()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (clientId, code, verifier) = await client.ApprovedCodeAsync(admin, project, Cancel);

        // Not the form, a repeat, a missing parameter, a bad verifier.
        using (var json = await client.PostAsJsonAsync("/oauth/token", new { grant_type = "authorization_code" }, Cancel))
        {
            Assert.Equal("invalid_request", await ErrorAsync(json, HttpStatusCode.BadRequest));
        }

        using (var repeated = await client.PostAsync("/oauth/token", new StringContent($"grant_type=authorization_code&code={code}&code={code}&client_id={clientId}&code_verifier={verifier}",
            System.Text.Encoding.ASCII, "application/x-www-form-urlencoded"), Cancel))
        {
            Assert.Equal("invalid_request", await ErrorAsync(repeated, HttpStatusCode.BadRequest));
        }

        using (var missing = await client.ExchangeAsync(clientId, code, "", Cancel))
        {
            Assert.Equal("invalid_request", await ErrorAsync(missing, HttpStatusCode.BadRequest));
        }

        using (var shortVerifier = await client.ExchangeAsync(clientId, code, "abc", Cancel))
        {
            Assert.Equal("invalid_request", await ErrorAsync(shortVerifier, HttpStatusCode.BadRequest));
        }

        using (var tooBig = await client.ExchangeAsync(clientId, code, verifier, Cancel, more: new Dictionary<string, string> { ["pad"] = new string('a', 9000) }))
        {
            Assert.Equal("invalid_request", await ErrorAsync(tooBig, HttpStatusCode.BadRequest));
        }

        using (var refresh = await client.ExchangeAsync(clientId, code, verifier, Cancel, more: new Dictionary<string, string> { ["grant_type"] = "refresh_token" }))
        {
            Assert.Equal("unsupported_grant_type", await ErrorAsync(refresh, HttpStatusCode.BadRequest));
        }

        using (var secret = await client.ExchangeAsync(clientId, code, verifier, Cancel, more: new Dictionary<string, string> { ["client_secret"] = "s" }))
        {
            Assert.Equal("invalid_client", await ErrorAsync(secret, HttpStatusCode.Unauthorized));
        }

        using (var basic = new HttpRequestMessage(HttpMethod.Post, "/oauth/token"))
        {
            basic.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["client_id"] = clientId,
                ["code_verifier"] = verifier,
            });
            basic.Headers.Authorization = new AuthenticationHeaderValue("Basic", "Y2xpZW50OnNlY3JldA==");
            Assert.Equal("invalid_client", await ErrorAsync(await client.SendAsync(basic, Cancel), HttpStatusCode.Unauthorized));
        }

        using (var unknown = await client.ExchangeAsync("oac_01m9nzsswmf15t6bx2hfn4998t", code, verifier, Cancel))
        {
            Assert.Equal("invalid_client", await ErrorAsync(unknown, HttpStatusCode.Unauthorized));
        }

        // None of those touched the code: it still works, with a Bearer header ignored and no redirect_uri.
        Assert.Equal(["unused"], await ColumnAsync(owner, "SELECT CASE WHEN used_at IS NULL THEN 'unused' ELSE 'used' END FROM ai.oauth_codes", Cancel));
        using var bearer = new HttpRequestMessage(HttpMethod.Post, "/oauth/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["client_id"] = clientId,
                ["code_verifier"] = verifier,
            }),
        };
        bearer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "ora_whatever");
        using var issued = await client.SendAsync(bearer, Cancel);
        var token = await JsonAsync(issued, HttpStatusCode.OK, Cancel);
        Assert.Equal("no-cache", issued.Headers.Pragma.ToString());
        Assert.False(token.TryGetProperty("refresh_token", out _));
    }

    // covers: AC-15
    [Fact]
    public async Task Each_check_after_the_lock_burns_the_code()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var otherClient = await client.RegisterAsync(Cancel, "Other");

        var cases = new (string Name, Func<string, string, string, Task<HttpResponseMessage>> Send, string Error)[]
        {
            ("another client", (c, code, v) => client.ExchangeAsync(otherClient, code, v, Cancel), "invalid_grant"),
            ("another redirect", (c, code, v) => client.ExchangeAsync(c, code, v, Cancel, redirectUri: "http://127.0.0.1:1/other"), "invalid_grant"),
            ("wrong verifier", (c, code, v) => client.ExchangeAsync(c, code, v[..^1] + (v[^1] == 'a' ? 'b' : 'a'), Cancel), "invalid_grant"),
            ("another resource", (c, code, v) => client.ExchangeAsync(c, code, v, Cancel, more: new Dictionary<string, string> { ["resource"] = "https://other.example/mcp" }), "invalid_target"),
        };
        foreach (var (name, send, error) in cases)
        {
            var (clientId, code, verifier) = await client.ApprovedCodeAsync(admin, project, Cancel);
            using (var refused = await send(clientId, code, verifier))
            {
                Assert.True(error == await ErrorAsync(refused, HttpStatusCode.BadRequest), name);
            }

            // The right request now finds a used code.
            using var after = await client.ExchangeAsync(clientId, code, verifier, Cancel);
            Assert.Equal("invalid_grant", await ErrorAsync(after, HttpStatusCode.BadRequest));
        }

        // Expired.
        var (expiredClient, expiredCode, expiredVerifier) = await client.ApprovedCodeAsync(admin, project, Cancel);
        await ExecuteAsync(owner, "UPDATE ai.oauth_codes SET expires_at = now() - interval '1 second' WHERE used_at IS NULL", Cancel);
        using (var expired = await client.ExchangeAsync(expiredClient, expiredCode, expiredVerifier, Cancel))
        {
            var body = await JsonAsync(expired, HttpStatusCode.BadRequest, Cancel);
            Assert.Equal("invalid_grant", body.GetProperty("error").GetString());
            Assert.Contains("expired", body.GetProperty("error_description").GetString(), StringComparison.Ordinal);
        }

        Assert.Empty(await ColumnAsync(owner, "SELECT 1::text FROM ai.agent_tokens", Cancel));
        Assert.Empty(await ColumnAsync(owner, "SELECT 1::text FROM ai.oauth_codes WHERE used_at IS NULL", Cancel));

        // The resource forms that normalize to the stored one are accepted.
        var (okClient, okCode, okVerifier) = await client.ApprovedCodeAsync(admin, project, Cancel);
        using var ok = await client.ExchangeAsync(okClient, okCode, okVerifier, Cancel, more: new Dictionary<string, string> { ["resource"] = "HTTPS://ORVANO.TEST/mcp/" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    // covers: AC-15
    [Fact]
    public async Task Unknown_codes_count_per_address_and_the_61st_is_limited_without_a_lookup()
    {
        var (host, _, _) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var clientId = await client.RegisterAsync(Cancel);
        var (verifier, _) = Pkce();

        async Task<HttpResponseMessage> GuessAsync(string peer)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = Pkce().Verifier,
                    ["client_id"] = clientId,
                    ["code_verifier"] = verifier,
                }),
            };
            request.Headers.Add(ApiTestHost.PeerHeader, peer);
            return await client.SendAsync(request, Cancel);
        }

        for (var i = 0; i < 60; i++)
        {
            using var miss = await GuessAsync("203.0.113.9");
            Assert.Equal("invalid_grant", await ErrorAsync(miss, HttpStatusCode.BadRequest));
        }

        using var limited = await GuessAsync("203.0.113.9");
        Assert.Equal("invalid_request", await ErrorAsync(limited, (HttpStatusCode)429));
        Assert.NotNull(limited.Headers.RetryAfter);
        using var other = await GuessAsync("203.0.113.10");
        Assert.Equal("invalid_grant", await ErrorAsync(other, HttpStatusCode.BadRequest));
    }

    // covers: AC-16
    [Fact]
    public async Task A_reused_code_revokes_the_token_even_with_a_wrong_verifier_and_concurrent_exchanges_give_one_token()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var (clientId, code, verifier) = await client.ApprovedCodeAsync(admin, project, Cancel);
        using (var first = await client.ExchangeAsync(clientId, code, verifier, Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        using (var reuse = await client.ExchangeAsync(clientId, code, "x" + verifier[1..], Cancel))
        {
            Assert.Equal("invalid_grant", await ErrorAsync(reuse, HttpStatusCode.BadRequest));
        }

        Assert.Equal(["oauth_code_reused"], await ColumnAsync(owner, "SELECT revoked_reason FROM ai.agent_tokens", Cancel));
        Assert.Equal(["agent_token.revoked system"],
            await ColumnAsync(owner, "SELECT action || ' ' || actor_type FROM core.audit_events WHERE action = 'agent_token.revoked'", Cancel));

        var (raceClient, raceCode, raceVerifier) = await client.ApprovedCodeAsync(admin, project, Cancel);
        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.ExchangeAsync(raceClient, raceCode, raceVerifier, Cancel)));
        Assert.Single(answers, a => a.StatusCode == HttpStatusCode.OK);
        Assert.Equal(3, answers.Count(a => a.StatusCode == HttpStatusCode.BadRequest));
        foreach (var answer in answers)
        {
            answer.Dispose();
        }

        Assert.Equal(["oauth_code_reused", "oauth_code_reused"], await ColumnAsync(owner, "SELECT revoked_reason FROM ai.agent_tokens ORDER BY created_at", Cancel));
    }

    // covers: AC-17
    [Fact]
    public async Task The_approver_caps_the_issue_at_exchange()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Ai:AgentTokens:MaxLivePerProject"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (memberId, developer) = await host.JoinAsync(admin, "developer", Cancel);

        async Task ExpectRefusedAsync((string ClientId, string Code, string Verifier) grant, string reason)
        {
            using var response = await client.ExchangeAsync(grant.ClientId, grant.Code, grant.Verifier, Cancel);
            var body = await JsonAsync(response, HttpStatusCode.BadRequest, Cancel);
            Assert.Equal("invalid_grant", body.GetProperty("error").GetString());
            Assert.Contains(reason, body.GetProperty("error_description").GetString(), StringComparison.Ordinal);
        }

        // Demoted to viewer between approve and exchange.
        var demoted = await client.ApprovedCodeAsync(developer, project, Cancel);
        await ExecuteAsync(owner, $"UPDATE projects.members SET role = 'viewer' WHERE id = '{Orvano.Wire.Ids.MemberId.Parse(memberId, null).Value}'", Cancel);
        await ExpectRefusedAsync(demoted, "may no longer issue");
        await ExecuteAsync(owner, $"UPDATE projects.members SET role = 'developer' WHERE id = '{Orvano.Wire.Ids.MemberId.Parse(memberId, null).Value}'", Cancel);

        // A lifetime above today's maximum.
        var longLived = await client.ApprovedCodeAsync(admin, project, Cancel, expiresInSeconds: 86_400 * 20);
        await ExecuteAsync(owner, "UPDATE ai.oauth_codes SET lifetime_seconds = 86400 * 40 WHERE used_at IS NULL", Cancel);
        await ExpectRefusedAsync(longLived, "longer than");

        // The project's token limit.
        var full = await client.ApprovedCodeAsync(admin, project, Cancel);
        await client.IssueAgentTokenAsync(admin, project, Cancel);
        await client.IssueAgentTokenAsync(admin, project, Cancel);
        await ExpectRefusedAsync(full, "most live agent tokens");
        await ExecuteAsync(owner, "UPDATE ai.agent_tokens SET revoked_at = now(), revoked_reason = 'person'", Cancel);

        // Removed from the organization.
        var removed = await client.ApprovedCodeAsync(developer, project, Cancel);
        using (var remove = await client.SendAsync(Request(HttpMethod.Delete, $"/v1/members/{memberId}", admin), Cancel))
        {
            Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);
        }

        await ExpectRefusedAsync(removed, "may no longer issue");

        // The project deleted.
        var gone = await client.ApprovedCodeAsync(admin, project, Cancel);
        using (var delete = await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel))
        {
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        }

        using var deleted = await client.ExchangeAsync(gone.ClientId, gone.Code, gone.Verifier, Cancel);
        Assert.Equal("invalid_grant", await ErrorAsync(deleted, HttpStatusCode.BadRequest));
        Assert.Equal(["0"], await ColumnAsync(owner, "SELECT count(*)::text FROM ai.agent_tokens WHERE oauth_client_id IS NOT NULL", Cancel));
    }
}
