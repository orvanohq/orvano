// Request bodies are written inline so each test reads as the call it makes.
#pragma warning disable CA1861

using System.Net;
using System.Security.Cryptography;
using System.Text;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Issuing an agent token and calling with it end to end (spec 0033, AC-1, AC-7, AC-9, AC-16, AC-17).</summary>
public sealed class AgentTokenThreadTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_create_answers_the_token_once_and_stores_only_its_hash_hint_and_issuer_with_its_event_and_audit_row()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        using var response = await client.SendAsync(InProject(HttpMethod.Post, "/v1/agent_tokens", admin, project,
            new { name = " Claude Code ", scopes = new[] { "admin", "database.write", "auth.read", "database.write" } }), Cancel);
        var body = await JsonAsync(response, HttpStatusCode.Created, Cancel);
        var id = body.GetProperty("id").GetString()!;
        var token = body.GetProperty("token").GetString()!;

        Assert.Matches(TokenPattern, token);
        Assert.StartsWith("agt_", id, StringComparison.Ordinal);
        Assert.Equal($"/v1/agent_tokens/{id}", response.Headers.Location?.OriginalString);
        Assert.Equal("Claude Code", body.GetProperty("name").GetString());
        Assert.Equal(["auth.read", "database.write", "admin"], body.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal("live", body.GetProperty("status").GetString());
        Assert.False(body.GetProperty("dry_run_only").GetBoolean());
        Assert.Equal(token[^4..], body.GetProperty("secret_hint").GetString());
        Assert.Equal(admin.AccountId, body.GetProperty("issued_by").GetProperty("id").GetString());
        Assert.Equal(Name, body.GetProperty("issued_by").GetProperty("name").GetString());
        var created = body.GetProperty("created_at").GetDateTimeOffset();
        Assert.Equal(created.AddHours(8), body.GetProperty("expires_at").GetDateTimeOffset());

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        Assert.Equal([hash], await ColumnAsync(owner, "SELECT encode(secret_hash, 'hex') FROM ai.agent_tokens", Cancel));
        Assert.Equal(["Claude Code"], await ColumnAsync(owner, "SELECT payload->>'name' FROM core.outbox_events WHERE type = 'agent_token.created'", Cancel));
        Assert.Equal([$"account {AccountId.Parse(admin.AccountId, null).Value}"], await ColumnAsync(owner,
            "SELECT actor_type || ' ' || actor_id FROM core.audit_events WHERE action = 'agent_token.created'", Cancel));
        Assert.Equal([token[^4..]], await ColumnAsync(owner, "SELECT diff->'after'->>'secret_hint' FROM core.audit_events WHERE action = 'agent_token.created'", Cancel));

        var read = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/agent_tokens/{id}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(read.TryGetProperty("token", out _));
        Assert.Equal(Name, read.GetProperty("issued_by").GetProperty("name").GetString());
    }

    [Fact]
    public async Task An_agent_runs_as_itself_in_its_project_and_its_changes_name_it_in_events_and_audit_rows()
    {
        var (host, owner, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (issued, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"], name: "Claude Code");
        var id = issued.GetProperty("id").GetString()!;

        var whoami = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/test/keys/read", token), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("Agent", whoami.GetProperty("actor_type").GetString());
        Assert.Equal("Claude Code", whoami.GetProperty("actor_name").GetString());
        Assert.Equal(project, whoami.GetProperty("project_id").GetString());

        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/test/keys/write", token, json: new { }), Cancel), HttpStatusCode.OK, Cancel);
        var raw = AgentTokenId.Parse(id, null).Value;
        Assert.Equal([$"agent:{raw}"], await ColumnAsync(owner, "SELECT actor_type || ':' || actor_id FROM core.outbox_events WHERE type = 'probe.noted'", Cancel));

        // The agent's own token: its body and project, and its own audit events.
        var current = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", token), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(id, current.GetProperty("id").GetString());
        Assert.Equal("Store", current.GetProperty("project").GetProperty("name").GetString());
        Assert.False(current.TryGetProperty("token", out _));

        // A management call open to agents runs within its scope, and one closed to them is refused.
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/db/default/schema", token), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/projects/{project}", token), Cancel), HttpStatusCode.OK, Cancel);
        var refused = await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_tokens", token), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Contains("agent token may not call", refused.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/members", token), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/account/session", token), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");

        // Its revoke is the agent's own change, and its own audit list shows it.
        var revoke = await client.SendAsync(AsAgent(HttpMethod.Delete, "/v1/agent_token", token), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        Assert.Equal([$"agent {raw} Claude Code agent"], await ColumnAsync(owner,
            "SELECT actor_type || ' ' || actor_id || ' ' || actor_name || ' ' || (diff->'after'->>'reason') FROM core.audit_events WHERE action = 'agent_token.revoked'", Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", token), Cancel), HttpStatusCode.Unauthorized, "agent_token.revoked");
    }

    [Fact]
    public async Task An_agent_reads_only_its_own_audit_events_and_other_callers_cannot_use_the_agent_endpoints()
    {
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (first, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.write"], name: "First");
        var (_, other) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.write"], name: "Second");

        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/default/migrations", token, json: new { operations = new[] { CreateTable("notes") } }), Cancel), HttpStatusCode.Created, Cancel);
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/default/migrations", other, json: new { operations = new[] { CreateTable("other") } }), Cancel), HttpStatusCode.Created, Cancel);

        var events = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token/audit_events", token), Cancel), HttpStatusCode.OK, Cancel);
        var rows = events.GetProperty("data").EnumerateArray().ToList();
        Assert.NotEmpty(rows);
        Assert.All(rows, e => Assert.Equal(first.GetProperty("id").GetString(), e.GetProperty("actor").GetProperty("id").GetString()));
        Assert.Contains(rows, e => e.GetProperty("action").GetString() == "migration.planned");

        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel);
        var byKey = await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/agent_token", key), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Equal("Only an agent token may call this.", byKey.GetProperty("detail").GetString());
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/agent_token/audit_events", key), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
    }

    [Fact]
    public async Task Unusable_tokens_answer_their_own_code_and_the_handler_does_not_run()
    {
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (issued, token) = await client.IssueAgentTokenAsync(admin, project, Cancel);

        var malformed = await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", "ora_short"), Cancel);
        await ApiTestHost.ProblemAsync(malformed, HttpStatusCode.Unauthorized, "agent_token.invalid");
        Assert.Contains("invalid_token", malformed.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", "ora_" + new string('a', 48)), Cancel), HttpStatusCode.Unauthorized, "agent_token.invalid");

        var revoke = await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/agent_tokens/{issued.GetProperty("id").GetString()}", admin, project), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/test/keys/read", token), Cancel), HttpStatusCode.Unauthorized, "agent_token.revoked");

        // An anonymous endpoint never reads the token.
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/test/keys/open", "ora_short"), Cancel), HttpStatusCode.OK, Cancel);
    }
}
