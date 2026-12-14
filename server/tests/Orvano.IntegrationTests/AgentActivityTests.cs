// Tool arguments are written inline so each call reads as the agent sends it.
#pragma warning disable CA1861

using System.Net;
using System.Text.Json;
using Npgsql;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuditTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CliTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The "via MCP" mark and the AI area's two reads (spec 0080, AC-1 to AC-6, AC-19): a tool call stores its tool's name on
/// the audit row it writes, nothing a caller sends can set it, and <c>agent_activity.list</c> and <c>mcp_setup.get</c>
/// answer what the console needs and nothing more.
/// </summary>
public sealed class AgentActivityTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static HttpRequestMessage Activity(TestSession session, string project, string query = "") =>
        InProject(HttpMethod.Get, "/v1/agent_activity" + (query.Length == 0 ? "" : "?" + query), session, project);

    private static async Task<List<JsonElement>> ItemsAsync(HttpClient client, HttpRequestMessage request) =>
        [.. (await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel)).GetProperty("data").EnumerateArray()];

    // covers: AC-1, AC-2, AC-3, AC-19
    [Fact]
    public async Task A_tool_call_stores_its_tool_and_nothing_a_caller_sends_sets_the_mark()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["storage.read", "storage.write"]);

        // Through /mcp, with outer headers named like the mark: the row carries the tool's real name.
        await using (var mcp = await host.McpAsync(token, Cancel, new Dictionary<string, string> { ["Orvano-Mcp-Tool"] = "forged_tool", ["mcp_tool"] = "forged_tool" }))
        {
            var created = await mcp.CallToolAsync("create_bucket", new Dictionary<string, object?> { ["name"] = "photos", ["mcp_tool"] = "forged_tool" }, cancellationToken: Cancel);
            Assert.True(created.IsError, "An unknown argument is refused before anything runs.");
            var made = await mcp.CallToolAsync("create_bucket", new Dictionary<string, object?> { ["name"] = "photos" }, cancellationToken: Cancel);
            Assert.False(made.IsError, made.Text());
        }

        // Straight to /v1 with the same token and the same forged names: the row carries null.
        var direct = AgentTestSupport.AsAgent(HttpMethod.Post, "/v1/storage/buckets", token, json: new { name = "docs" });
        direct.Headers.TryAddWithoutValidation("Orvano-Mcp-Tool", "forged_tool");
        direct.Headers.TryAddWithoutValidation("mcp_tool", "forged_tool");
        await JsonAsync(await client.SendAsync(direct, Cancel), HttpStatusCode.Created, Cancel);

        // A person's change carries null too.
        await client.CreateBucketAsync(admin, project, new { name = "people" });

        Assert.Equal(
            ["bucket.created agent create_bucket", "bucket.created agent -", "bucket.created account -"],
            await ColumnAsync(owner, """
                SELECT action || ' ' || actor_type || ' ' || coalesce(mcp_tool, '-') FROM core.audit_events
                WHERE action = 'bucket.created' ORDER BY occurred_at, id
                """, Cancel));
        Assert.Empty(await ColumnAsync(owner, "SELECT id::text FROM core.audit_events WHERE mcp_tool = 'forged_tool'", Cancel));
        Assert.Empty(await ColumnAsync(owner, "SELECT id::text FROM core.audit_events WHERE actor_type <> 'agent' AND mcp_tool IS NOT NULL", Cancel));

        // The admin's instance log answers the field too.
        var listed = await ListAsync(client, admin, "action=bucket.created&limit=10");
        Assert.Equal(["-", "-", "create_bucket"], listed.GetProperty("data").EnumerateArray()
            .Select(e => e.GetProperty("mcp_tool").ValueKind == JsonValueKind.Null ? "-" : e.GetProperty("mcp_tool").GetString()!));
    }

    // covers: AC-1, AC-19
    [Fact]
    public async Task The_app_login_inserts_the_mark_the_check_refuses_it_off_agent_rows_and_no_row_changes()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var host = await new OrvanoAppFactory(owner).StartAsync(Cancel);
        var app = AppLoginOf(host, owner);

        await ExecuteAsync(app, """
            INSERT INTO core.audit_events (id, actor_type, actor_id, action, target_type, mcp_tool, occurred_at)
            VALUES (gen_random_uuid(), 'agent', gen_random_uuid(), 'thing.made', 'thing', 'create_bucket', now())
            """, Cancel);
        await AssertPostgresErrorAsync(PostgresErrorCodes.CheckViolation, () => ExecuteAsync(app, """
            INSERT INTO core.audit_events (id, actor_type, actor_id, action, target_type, mcp_tool, occurred_at)
            VALUES (gen_random_uuid(), 'account', gen_random_uuid(), 'thing.made', 'thing', 'create_bucket', now())
            """, Cancel));
        await AssertPostgresErrorAsync(PostgresErrorCodes.CheckViolation, () => ExecuteAsync(app, """
            INSERT INTO core.audit_events (id, actor_type, actor_id, action, target_type, mcp_tool, occurred_at)
            VALUES (gen_random_uuid(), 'agent', gen_random_uuid(), 'thing.made', 'thing', '', now())
            """, Cancel));
        await AssertPostgresErrorAsync("23001", () => ExecuteAsync(owner, "UPDATE core.audit_events SET mcp_tool = NULL", Cancel));
        Assert.Equal("create_bucket", await ScalarAsync<string>(owner, "SELECT mcp_tool FROM core.audit_events WHERE action = 'thing.made'", Cancel));
    }

    // covers: AC-5, AC-19
    [Fact]
    public async Task The_activity_answers_only_the_projects_agent_rows_with_every_filter_and_page()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        var (first, firstToken) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["storage.read", "storage.write"], name: "Claude Code");
        var (_, secondToken) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["storage.read", "storage.write"], name: "Cursor (orvano mcp)");
        var (otherBody, otherToken) = await client.IssueAgentTokenAsync(admin, other, Cancel, scopes: ["storage.read", "storage.write"]);

        await using (var mcp = await host.McpAsync(firstToken, Cancel))
        {
            Assert.False((await mcp.CallToolAsync("create_bucket", new Dictionary<string, object?> { ["name"] = "photos" }, cancellationToken: Cancel)).IsError);
        }

        await JsonAsync(await client.SendAsync(AgentTestSupport.AsAgent(HttpMethod.Post, "/v1/storage/buckets", secondToken, json: new { name = "docs" }), Cancel), HttpStatusCode.Created, Cancel);
        await JsonAsync(await client.SendAsync(AgentTestSupport.AsAgent(HttpMethod.Post, "/v1/storage/buckets", otherToken, json: new { name = "elsewhere" }), Cancel), HttpStatusCode.Created, Cancel);
        await client.CreateBucketAsync(admin, project, new { name = "people" });

        var all = await ItemsAsync(client, Activity(admin, project));
        Assert.Equal(["Cursor (orvano mcp) - bucket.created", "Claude Code create_bucket bucket.created"],
            all.Select(e => $"{e.GetProperty("agent").GetProperty("name").GetString()} {Tool(e)} {e.GetProperty("action").GetString()}"));
        Assert.All(all, e =>
        {
            Assert.False(e.TryGetProperty("ip", out _));
            Assert.False(e.TryGetProperty("organization_id", out _));
            Assert.StartsWith("agt_", e.GetProperty("agent").GetProperty("id").GetString(), StringComparison.Ordinal);
            Assert.Equal(JsonValueKind.Object, e.GetProperty("diff").ValueKind);
        });

        var firstId = first.GetProperty("id").GetString()!;
        Assert.Equal(["create_bucket"], (await ItemsAsync(client, Activity(admin, project, "via=mcp"))).Select(Tool));
        Assert.Equal(["-"], (await ItemsAsync(client, Activity(admin, project, "via=api"))).Select(Tool));
        Assert.Equal(["create_bucket"], (await ItemsAsync(client, Activity(admin, project, $"agent_token_id={firstId}"))).Select(Tool));
        Assert.Empty(await ItemsAsync(client, Activity(admin, project, $"agent_token_id={otherBody.GetProperty("id").GetString()}")));
        Assert.Empty(await ItemsAsync(client, Activity(admin, project, "agent_token_id=" + Orvano.Wire.Ids.AgentTokenId.From(Guid.CreateVersion7()))));
        var future = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Empty(await ItemsAsync(client, Activity(admin, project, $"occurred_from={future}")));
        Assert.Equal(2, (await ItemsAsync(client, Activity(admin, project, $"occurred_until={future}"))).Count);

        // Paging: one at a time, newest first, then the cursor.
        var page = await JsonAsync(await client.SendAsync(Activity(admin, project, "limit=1"), Cancel), HttpStatusCode.OK, Cancel);
        var cursor = page.GetProperty("next_cursor").GetString()!;
        var next = await ItemsAsync(client, Activity(admin, project, "limit=1&cursor=" + Uri.EscapeDataString(cursor)));
        Assert.Equal("create_bucket", Tool(Assert.Single(next)));

        // Every refusal of a bad filter is one validation problem with every field.
        var bad = await ApiTestHost.ProblemAsync(await client.SendAsync(Activity(admin, project, "via=ftp&agent_token_id=key_x&occurred_from=yesterday"), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(["agent_token_id", "via", "occurred_from"], bad.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("field").GetString()));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Activity(admin, project, "occurred_from=2026-12-02T00:00:00Z&occurred_until=2026-12-01T00:00:00Z"), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Activity(admin, project, "limit=201"), Cancel), HttpStatusCode.BadRequest, "pagination.limit_invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Activity(admin, project, "cursor=nope"), Cancel), HttpStatusCode.BadRequest, "pagination.cursor_invalid");

        // Reading writes nothing.
        var rows = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events", Cancel);
        await ItemsAsync(client, Activity(admin, project));
        Assert.Equal(rows, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events", Cancel));
    }

    // covers: AC-5, AC-16, AC-19
    [Fact]
    public async Task A_viewer_and_a_cli_login_read_without_the_diff_and_keys_tokens_and_strangers_are_refused()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["storage.read", "storage.write"]);
        await JsonAsync(await client.SendAsync(AgentTestSupport.AsAgent(HttpMethod.Post, "/v1/storage/buckets", token, json: new { name = "docs" }), Cancel), HttpStatusCode.Created, Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel, "viewer@orvano.example.com");
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel, "developer@orvano.example.com");

        Assert.Equal(JsonValueKind.Object, Assert.Single(await ItemsAsync(client, Activity(developer, project))).GetProperty("diff").ValueKind);
        Assert.Equal(JsonValueKind.Null, Assert.Single(await ItemsAsync(client, Activity(viewer, project))).GetProperty("diff").ValueKind);

        var cli = await client.CliLoginAsync(viewer, Cancel);
        var viaCli = Assert.Single(await ItemsAsync(client, WithCli(HttpMethod.Get, "/v1/agent_activity", cli.Token, project: project)));
        Assert.Equal(JsonValueKind.Null, viaCli.GetProperty("diff").ValueKind);

        await ApiTestHost.ProblemAsync(await client.SendAsync(AgentTestSupport.AsAgent(HttpMethod.Get, "/v1/agent_activity", token), Cancel),
            HttpStatusCode.Forbidden, "auth.forbidden");
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, scopes: [ApiScopes.StorageRead]);
        await ApiTestHost.ProblemAsync(await client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Get, "/v1/agent_activity", key), Cancel),
            HttpStatusCode.Forbidden, "auth.forbidden");
    }

    // covers: AC-6, AC-19
    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, false, false)]
    public async Task The_setup_answers_each_options_state(bool mcp, bool oauth, bool enabled, bool oauthEnabled)
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Ai:Mcp:Enabled"] = mcp ? "true" : "false",
            ["Ai:OAuth:Enabled"] = oauth ? "true" : "false",
        });
        await using var _h = host;
        using var client = host.Client();
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel, "viewer@orvano.example.com");

        var setup = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/mcp_setup", viewer), Cancel), HttpStatusCode.OK, Cancel);
        var origin = OrvanoAppFactory.TestPublicUrl.TrimEnd('/');
        Assert.Equal((enabled, oauthEnabled, origin, origin + "/mcp"),
            (setup.GetProperty("enabled").GetBoolean(), setup.GetProperty("oauth_enabled").GetBoolean(), setup.GetProperty("server_url").GetString(), setup.GetProperty("url").GetString()));
        Assert.Equal(["enabled", "oauth_enabled", "server_url", "url"], setup.EnumerateObject().Select(p => p.Name));
    }

    private static string Tool(JsonElement entry) =>
        entry.GetProperty("mcp_tool").ValueKind == JsonValueKind.Null ? "-" : entry.GetProperty("mcp_tool").GetString()!;
}
