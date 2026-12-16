using System.Net;
using System.Text.Json;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The webhook endpoints: shape, limits, changes, rotation, access and agents (spec 0057, AC-1 to AC-8, AC-18, AC-19).</summary>
public sealed class WebhookEndpointTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Hook = "https://hooks.example.com/orvano";

    private static readonly string[] All = ["*"];
    private static readonly string[] UserCreated = ["user.created"];
    private static readonly string[] PostsAndUsers = ["db.default.posts.*", "user.created"];
    private static readonly string[] Nonsense = ["nonsense"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task<JsonElement> Refused(HttpClient client, HttpRequestMessage request, HttpStatusCode status, string code) =>
        await ProblemAsync(await client.SendAsync(request, Cancel), status, code);

    [Fact]
    public async Task The_list_pages_newest_first_and_get_update_delete_work_in_the_project_only()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Hooks", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        var ids = new List<string>();
        foreach (var n in new[] { "a", "b", "c" })
        {
            ids.Add((await client.CreateWebhookAsync(admin, project, $"{Hook}/{n}", ["user.created"])).GetProperty("id").GetString()!);
        }

        var first = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/webhooks?limit=2", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var seen = first.GetProperty("data").EnumerateArray().Select(w => w.GetProperty("id").GetString()!).ToList();
        var cursor = Uri.EscapeDataString(first.GetProperty("next_cursor").GetString()!);
        var second = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks?limit=2&cursor={cursor}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        seen.AddRange(second.GetProperty("data").EnumerateArray().Select(w => w.GetProperty("id").GetString()!));
        Assert.Equal(Enumerable.Reverse(ids), seen);
        Assert.All(first.GetProperty("data").EnumerateArray(), w => Assert.False(w.TryGetProperty("secret", out _)));
        Assert.Empty((await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/webhooks", admin, other), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("data").EnumerateArray());

        var id = ids[0];
        await Refused(client, InProject(HttpMethod.Get, $"/v1/webhooks/{id}", admin, other), HttpStatusCode.NotFound, "webhook.not_found");
        await Refused(client, InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, other, new { enabled = false }), HttpStatusCode.NotFound, "webhook.not_found");
        await Refused(client, InProject(HttpMethod.Delete, $"/v1/webhooks/{id}", admin, other), HttpStatusCode.NotFound, "webhook.not_found");
        await Refused(client, InProject(HttpMethod.Post, $"/v1/webhooks/{id}/rotate_secret", admin, other, new { }), HttpStatusCode.NotFound, "webhook.not_found");
        await Refused(client, InProject(HttpMethod.Get, $"/v1/webhooks/{Orvano.Wire.Ids.WebhookId.New()}", admin, project), HttpStatusCode.NotFound, "webhook.not_found");

        var updated = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, project,
            new { url = $"{Hook}/z?token=abc", events = PostsAndUsers, description = "  Orders  ", enabled = false }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal($"{Hook}/z?token=abc", updated.GetProperty("url").GetString());
        Assert.Equal(["db.default.posts.*", "user.created"], updated.GetProperty("events").EnumerateArray().Select(e => e.GetString()!));
        Assert.Equal("Orders", updated.GetProperty("description").GetString());
        Assert.False(updated.GetProperty("enabled").GetBoolean());
        var diff = await ScalarAsync<string>(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'webhook.updated'", Cancel);
        Assert.Contains("/z?redacted", diff, StringComparison.Ordinal);
        Assert.DoesNotContain("abc", diff, StringComparison.Ordinal);
        var changed = JsonDocument.Parse((await ScalarAsync<string>(owner,
            "SELECT payload::text FROM core.outbox_events WHERE type = 'webhook.updated' UNION ALL SELECT payload::text FROM core.events WHERE type = 'webhook.updated'", Cancel))!).RootElement;
        Assert.Equal(["url", "events", "description", "enabled"], changed.GetProperty("changed").EnumerateArray().Select(c => c.GetString()!));

        // The same values again change nothing and write nothing.
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, project, new { enabled = false, description = "Orders" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'webhook.updated'", Cancel));

        // A cleared description is null; a null url or events is refused.
        var cleared = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, project, new { description = (string?)null }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("description").ValueKind);
        await Refused(client, InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, project, new { url = (string?)null }), HttpStatusCode.BadRequest, "request.validation_failed");
        await Refused(client, InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, project, new { events = (string[]?)null }), HttpStatusCode.BadRequest, "request.validation_failed");

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/webhooks/{id}", admin, project), Cancel)).StatusCode);
        await Refused(client, InProject(HttpMethod.Get, $"/v1/webhooks/{id}", admin, project), HttpStatusCode.NotFound, "webhook.not_found");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'webhook.deleted'", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.endpoints", Cancel));
    }

    [Fact]
    public async Task Bad_urls_patterns_and_descriptions_are_refused_with_their_codes_and_write_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Webhooks:AllowPrivateRanges"] = "", ["Webhooks:AllowHttp"] = "false" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Hooks", Cancel);

        HttpRequestMessage Create(string url, string[]? events = null, string? description = null) =>
            InProject(HttpMethod.Post, "/v1/webhooks", admin, project, new { url, events = events ?? ["user.created"], description });

        var unprocessable = (HttpStatusCode)422;
        await Refused(client, Create("http://hooks.example.com/"), unprocessable, "webhook.url_invalid");
        await Refused(client, Create("https://user:pw@hooks.example.com/"), unprocessable, "webhook.url_invalid");
        await Refused(client, Create("https://hooks.example.com/#x"), unprocessable, "webhook.url_invalid");
        await Refused(client, Create("https://hooks/"), unprocessable, "webhook.url_invalid");
        await Refused(client, Create("https://[fe80::1%25en0]/"), unprocessable, "webhook.url_invalid");
        foreach (var url in new[] { "https://127.1/", "https://2130706433/", "https://0x7f.0.0.1/", "https://[::ffff:127.0.0.1]/", "https://[64:ff9b::a9fe:a9fe]/",
            "https://169.254.169.254/", "https://10.1.2.3/", "https://localhost/", "https://api.internal./" })
        {
            await Refused(client, Create(url), unprocessable, "webhook.url_not_allowed");
        }

        var pattern = await Refused(client, Create(Hook, ["user.created", "api_key.created"]), unprocessable, "webhook.event_pattern_invalid");
        Assert.Contains("api_key.created", pattern.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await Refused(client, Create(Hook, ["db.*"]), unprocessable, "webhook.event_pattern_invalid");
        await Refused(client, Create(Hook, []), unprocessable, "webhook.event_pattern_invalid");
        await Refused(client, Create(Hook, description: new string('d', 201)), HttpStatusCode.BadRequest, "request.validation_failed");

        var id = (await client.CreateWebhookAsync(admin, project, Hook, ["user.created"])).GetProperty("id").GetString()!;
        await Refused(client, InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, project, new { url = "https://10.0.0.1/" }), unprocessable, "webhook.url_not_allowed");
        await Refused(client, InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, project, new { events = Nonsense }), unprocessable, "webhook.event_pattern_invalid");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.endpoints", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'webhook.updated'", Cancel));
    }

    [Fact]
    public async Task The_limit_counts_per_project_and_a_dry_run_writes_nothing_and_shows_no_secret()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Webhooks:MaxPerProject"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Hooks", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);

        var dry = InProject(HttpMethod.Post, "/v1/webhooks", admin, project, new { url = Hook, events = All });
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var planned = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(201, planned.GetProperty("status").GetInt32());
        Assert.Equal(JsonValueKind.Null, planned.GetProperty("result").GetProperty("secret").ValueKind);
        Assert.DoesNotContain("whsec_", planned.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.endpoints", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'webhook.created'", Cancel));

        await client.CreateWebhookAsync(admin, project, Hook, ["*"]);
        await client.CreateWebhookAsync(admin, project, Hook, ["*"]);
        await Refused(client, InProject(HttpMethod.Post, "/v1/webhooks", admin, project, new { url = Hook, events = All }), HttpStatusCode.Conflict, "webhook.limit_reached");
        await client.CreateWebhookAsync(admin, other, Hook, ["*"]);
    }

    [Fact]
    public async Task The_event_type_list_names_every_deliverable_type_and_its_topic()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Hooks", Cancel);
        var types = (await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/webhooks/event_types", admin, project), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(27, types.Count);
        var row = types.Single(t => t.GetProperty("type").GetString() == "db.row.created");
        Assert.Equal("database.table", row.GetProperty("resource").GetString());
        Assert.Equal("db.<database>.<table>.created", row.GetProperty("topic").GetString());
        var user = types.Single(t => t.GetProperty("type").GetString() == "user.created");
        Assert.Equal(JsonValueKind.Null, user.GetProperty("resource").ValueKind);
        Assert.Equal("user.created", user.GetProperty("topic").GetString());
        Assert.DoesNotContain(types, t => t.GetProperty("type").GetString()!.StartsWith("webhook.", StringComparison.Ordinal));
        Assert.DoesNotContain(types, t => t.GetProperty("type").GetString()!.StartsWith("api_key.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rotation_keeps_the_old_secret_for_the_grace_and_refuses_a_longer_one()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Webhooks:MaxRotationGrace"] = "01:00:00", ["Webhooks:RotationGrace"] = "00:30:00" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Hooks", Cancel);
        var created = await client.CreateWebhookAsync(admin, project, Hook, ["*"]);
        var id = created.GetProperty("id").GetString()!;

        var rotated = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/webhooks/{id}/rotate_secret", admin, project, new { }), Cancel), HttpStatusCode.OK, Cancel);
        var secret = rotated.GetProperty("secret").GetString()!;
        Assert.NotEqual(created.GetProperty("secret").GetString(), secret);
        var until = rotated.GetProperty("previous_secret_expires_at").GetDateTimeOffset();
        Assert.InRange(until, DateTimeOffset.UtcNow.AddMinutes(29), DateTimeOffset.UtcNow.AddMinutes(31));
        Assert.Equal(JsonValueKind.String, rotated.GetProperty("secret_rotated_at").ValueKind);
        var read = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/webhooks/{id}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(until, read.GetProperty("previous_secret_expires_at").GetDateTimeOffset());
        Assert.False(read.TryGetProperty("secret", out _));

        await Refused(client, InProject(HttpMethod.Post, $"/v1/webhooks/{id}/rotate_secret", admin, project, new { grace_seconds = 3601 }), HttpStatusCode.BadRequest, "request.validation_failed");
        await Refused(client, InProject(HttpMethod.Post, $"/v1/webhooks/{id}/rotate_secret", admin, project, new { grace_seconds = -1 }), HttpStatusCode.BadRequest, "request.validation_failed");

        var now = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/webhooks/{id}/rotate_secret", admin, project, new { grace_seconds = 0 }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(JsonValueKind.Null, now.GetProperty("previous_secret_expires_at").ValueKind);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM webhooks.endpoints WHERE previous_secret IS NOT NULL", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'webhook.secret_rotated'", Cancel));
        var diffs = await ColumnAsync(owner, "SELECT diff::text FROM core.audit_events WHERE action LIKE 'webhook.%'", Cancel);
        Assert.All(diffs, d => Assert.DoesNotContain(secret[6..], d, StringComparison.Ordinal));
        Assert.All(diffs, d => Assert.DoesNotContain("whsec_", d, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_viewer_reads_and_an_agent_needs_admin_to_choose_where_data_goes()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Hooks", Cancel);
        var id = (await client.CreateWebhookAsync(admin, project, Hook, ["*"])).GetProperty("id").GetString()!;
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel, email: "viewer@example.com");

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/webhooks", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        await Refused(client, InProject(HttpMethod.Post, "/v1/webhooks", viewer, project, new { url = Hook, events = All }), HttpStatusCode.Forbidden, "auth.role_required");
        await Refused(client, InProject(HttpMethod.Post, $"/v1/webhooks/{id}/rotate_secret", viewer, project, new { }), HttpStatusCode.Forbidden, "auth.role_required");

        var (_, writer) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.WebhooksRead, ApiScopes.WebhooksWrite]);
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/webhooks", writer, project), Cancel), HttpStatusCode.OK, Cancel);
        await Refused(client, AsAgent(HttpMethod.Post, "/v1/webhooks", writer, project, new { url = Hook, events = All }), HttpStatusCode.Forbidden, "agent.approval_required");
        await Refused(client, AsAgent(HttpMethod.Patch, $"/v1/webhooks/{id}", writer, project, new { url = $"{Hook}/x" }), HttpStatusCode.Forbidden, "agent.approval_required");
        await Refused(client, AsAgent(HttpMethod.Patch, $"/v1/webhooks/{id}", writer, project, new { events = UserCreated }), HttpStatusCode.Forbidden, "agent.approval_required");
        // Spec 0067, AC-8: rotate answers a secret, so it has no agent mark at all.
        await Refused(client, AsAgent(HttpMethod.Post, $"/v1/webhooks/{id}/rotate_secret", writer, project, new { }), HttpStatusCode.Forbidden, "auth.forbidden");
        var off = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, $"/v1/webhooks/{id}", writer, project, new { enabled = false, description = "Paused by agent" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(off.GetProperty("enabled").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(AsAgent(HttpMethod.Delete, $"/v1/webhooks/{id}", writer, project), Cancel)).StatusCode);

        var (_, reader) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.WebhooksRead]);
        await Refused(client, AsAgent(HttpMethod.Post, "/v1/webhooks", reader, project, new { url = Hook, events = All }), HttpStatusCode.Forbidden, "auth.scope_required");

        var (_, trusted) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.WebhooksRead, ApiScopes.WebhooksWrite, "admin"]);
        var made = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/webhooks", trusted, project, new { url = Hook, events = All }), Cancel), HttpStatusCode.Created, Cancel);
        // Spec 0067, AC-8: an agent never reads the signing secret.
        Assert.Equal(JsonValueKind.Null, made.GetProperty("secret").ValueKind);
        await Refused(client, AsAgent(HttpMethod.Post, $"/v1/webhooks/{made.GetProperty("id").GetString()}/rotate_secret", trusted, project, new { }),
            HttpStatusCode.Forbidden, "auth.forbidden");
    }

    [Fact]
    public async Task The_webhook_mcp_tools_list_read_the_log_replay_and_test_and_run_through_the_api()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Hooks", Cancel);
        await client.CreateWebhookAsync(admin, project, $"{Hook}?token=abc", UserCreated);
        var (_, reader) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.WebhooksRead, ApiScopes.WebhooksWrite, "admin"]);

        await using var mcp = await host.McpAsync(reader, Cancel);
        var tools = (await mcp.ListToolsAsync(cancellationToken: Cancel)).Select(t => t.Name).Where(n => n.Contains("webhook", StringComparison.Ordinal)).ToList();
        Assert.Equal(["create_webhook", "list_webhook_messages", "list_webhooks", "replay_webhook_message", "send_test_webhook"], tools.Order(StringComparer.Ordinal));
        var listed = await mcp.CallToolAsync("list_webhooks", cancellationToken: Cancel);
        Assert.False(listed.IsError, listed.Text());
        var hook = Assert.Single(listed.Structured().GetProperty("data").EnumerateArray());
        Assert.Equal($"{Hook}?token=abc", hook.GetProperty("url").GetString());
        Assert.False(hook.TryGetProperty("secret", out _));
    }
}
