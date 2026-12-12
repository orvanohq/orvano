// Request bodies are written inline so each call reads as the client sends it.
#pragma warning disable CA1861

using System.Net;
using System.Net.Http.Json;
using static Orvano.IntegrationTests.AgentOAuthTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The thread of spec 0063: an MCP client registers, a person approves in the console, the client swaps the code and calls <c>/mcp</c>.</summary>
public sealed class AgentOAuthThreadTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-5, AC-9, AC-10, AC-11, AC-14, AC-19, AC-23
    [Fact]
    public async Task An_mcp_client_signs_in_through_the_browser_and_calls_mcp_with_the_token()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        // The client registers (AC-5).
        using var registered = await client.PostAsJsonAsync("/oauth/register",
            new { client_name = "Claude Code", redirect_uris = new[] { RedirectUri }, token_endpoint_auth_method = "client_secret_basic", grant_types = new[] { "authorization_code", "refresh_token" } }, Cancel);
        var registration = await JsonAsync(registered, HttpStatusCode.Created, Cancel);
        Assert.Equal("no-store", registered.Headers.CacheControl?.ToString());
        var clientId = registration.GetProperty("client_id").GetString()!;
        Assert.StartsWith("oac_", clientId, StringComparison.Ordinal);
        Assert.Equal("none", registration.GetProperty("token_endpoint_auth_method").GetString());
        Assert.Equal(["authorization_code"], registration.GetProperty("grant_types").EnumerateArray().Select(g => g.GetString()));

        // The browser opens the authorize link and lands on the console with the request in its cookie (AC-9).
        var (verifier, challenge) = Pkce();
        var handle = await client.AuthorizeAsync(AuthorizeUrl(clientId, challenge, state: "xyz", scope: "database.read database.write nonsense"), Cancel);
        Assert.Equal(43, handle.Length);
        Assert.Equal(["pending"], await ColumnAsync(owner, "SELECT status FROM ai.oauth_requests", Cancel));

        // The console reads it (AC-10): the client, where it returns, the known scopes only.
        using (var read = await client.SendAsync(Consent(HttpMethod.Get, "/v1/agent_authorization", admin, handle), Cancel))
        {
            var body = await JsonAsync(read, HttpStatusCode.OK, Cancel);
            Assert.Equal("Claude Code", body.GetProperty("client").GetProperty("name").GetString());
            Assert.Equal("registered", body.GetProperty("client").GetProperty("kind").GetString());
            Assert.Equal("http://127.0.0.1:33418", body.GetProperty("redirect_origin").GetString());
            Assert.True(body.GetProperty("redirect_loopback").GetBoolean());
            Assert.Equal(["database.read", "database.write"], body.GetProperty("requested_scopes").EnumerateArray().Select(s => s.GetString()));
            Assert.Equal("Claude Code", body.GetProperty("suggested_name").GetString());
            Assert.Equal(OrvanoAppFactory.TestPublicUrl + "/mcp", body.GetProperty("resource").GetString());
        }

        // Without the browser's cookie the request is not found.
        using (var other = await client.SendAsync(Consent(HttpMethod.Get, "/v1/agent_authorization", admin, null), Cancel))
        {
            await JsonAsync(other, HttpStatusCode.NotFound, Cancel);
        }

        // The person approves (AC-11); the code goes back with state and iss.
        var redirect = await client.ApproveAsync(admin, handle, project, Cancel);
        Assert.StartsWith(RedirectUri + "?", redirect, StringComparison.Ordinal);
        var answer = QueryOf(redirect);
        Assert.Equal("xyz", answer["state"]);
        Assert.Equal(OrvanoAppFactory.TestPublicUrl, answer["iss"]);
        Assert.Equal(43, answer["code"].Length);

        // A second decision is refused.
        using (var again = await client.SendAsync(Consent(HttpMethod.Post, "/v1/agent_authorization/deny", admin, handle), Cancel))
        {
            Assert.Equal("agent_authorization.decided", (await JsonAsync(again, HttpStatusCode.Conflict, Cancel)).GetProperty("code").GetString());
        }

        // The exchange (AC-14).
        using var exchanged = await client.ExchangeAsync(clientId, answer["code"], verifier, Cancel);
        var token = await JsonAsync(exchanged, HttpStatusCode.OK, Cancel);
        Assert.Equal("no-store", exchanged.Headers.CacheControl?.ToString());
        Assert.Equal("Bearer", token.GetProperty("token_type").GetString());
        Assert.Equal("database.read database.write", token.GetProperty("scope").GetString());
        Assert.InRange(token.GetProperty("expires_in").GetInt64(), 28_700, 28_800);
        var secret = token.GetProperty("access_token").GetString()!;
        Assert.StartsWith("ora_", secret, StringComparison.Ordinal);

        // The code works once.
        using (var reused = await client.ExchangeAsync(clientId, answer["code"], verifier, Cancel))
        {
            Assert.Equal("invalid_grant", (await JsonAsync(reused, HttpStatusCode.BadRequest, Cancel)).GetProperty("error").GetString());
        }

        Assert.Equal(["oauth_code_reused"], await ColumnAsync(owner, "SELECT revoked_reason FROM ai.agent_tokens", Cancel));

        // A fresh sign in gives a working token: it reaches /mcp (AC-19).
        var (_, second) = await client.SignInAgentAsync(admin, project, Cancel);
        await using var mcp = await host.McpAsync(second.GetProperty("access_token").GetString(), Cancel);
        var tools = await mcp.ListToolsAsync(cancellationToken: Cancel);
        Assert.Contains(tools, t => t.Name == "query_rows");

        // The token list shows where it came from (AC-19).
        using (var list = await client.SendAsync(Consent(HttpMethod.Get, "/v1/agent_tokens?status=all", admin, null, project), Cancel))
        {
            var rows = (await JsonAsync(list, HttpStatusCode.OK, Cancel)).GetProperty("data").EnumerateArray().ToList();
            Assert.Equal(2, rows.Count);
            Assert.All(rows, r => Assert.Equal("Claude Code", r.GetProperty("oauth_client").GetProperty("name").GetString()));
        }

        // Events and audit rows (AC-23).
        var audit = await ColumnAsync(owner, "SELECT action || ' ' || actor_type FROM core.audit_events WHERE action LIKE 'agent_%' ORDER BY occurred_at, id", Cancel);
        Assert.Equal(["agent_authorization.approved account", "agent_token.created account", "agent_token.revoked system",
            "agent_authorization.approved account", "agent_token.created account"], audit);
    }
}
