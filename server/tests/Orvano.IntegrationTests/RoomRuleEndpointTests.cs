using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0044, AC-8 and AC-9: the room rule endpoints, their checks, events, dry runs and agents.</summary>
public sealed class RoomRuleEndpointTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Path = "/v1/realtime/room_rules";

    private static readonly string[] Users = ["users"];
    private static readonly string[] Staff = ["label:staff"];
    private static readonly string[] AnyOne = ["any"];
    private static readonly string[] Messy = ["users", "label:staff", "users", "any"];
    private static readonly string[] BadJoin = ["users", "nobody"];
    private static readonly string[] BadSend = ["label:"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-8
    [Fact]
    public async Task A_rule_is_created_read_changed_and_deleted_with_one_event_each()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Rules", Cancel);
        var superuser = postgres.SuperuserFor(owner);
        const string Events = "SELECT count(*) FROM core.outbox_events WHERE type LIKE 'room_rule.%'";

        Assert.Empty((await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, Path, admin, project), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("data").EnumerateArray());

        using var created = await client.SendAsync(InProject(HttpMethod.Post, Path, admin, project,
            new { prefix = "chat.team", join = Messy }), Cancel);
        var rule = await JsonAsync(created, HttpStatusCode.Created, Cancel);
        Assert.Equal("/v1/realtime/room_rules/chat.team", created.Headers.Location?.OriginalString);
        Assert.Equal("chat.team", rule.GetProperty("prefix").GetString());
        Assert.Equal(["any", "users", "label:staff"], Strings(rule.GetProperty("join")));
        Assert.Equal(["users"], Strings(rule.GetProperty("send")));
        Assert.Equal(1L, await ScalarAsync<long>(superuser, Events, Cancel));

        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, Path, admin, project, new { prefix = "chat.team" }), Cancel),
            HttpStatusCode.Conflict, "realtime.room_rule_exists");

        var read = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"{Path}/chat.team", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(rule.GetRawText(), read.GetRawText());

        var updated = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"{Path}/chat.team", admin, project, new { send = Staff }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["label:staff"], Strings(updated.GetProperty("send")));
        Assert.Equal(["any", "users", "label:staff"], Strings(updated.GetProperty("join")));
        Assert.Equal(2L, await ScalarAsync<long>(superuser, Events, Cancel));

        // No change: 200 and no event.
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"{Path}/chat.team", admin, project, new { send = Staff }), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"{Path}/chat.team", admin, project, new { }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(2L, await ScalarAsync<long>(superuser, Events, Cancel));

        // An empty list allows nobody; null is refused.
        var empty = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"{Path}/chat.team", admin, project, new { join = Array.Empty<string>() }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Empty(empty.GetProperty("join").EnumerateArray());
        var refused = await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"{Path}/chat.team", admin, project, new { join = (string[]?)null }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("required", FieldError(refused, "join"));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"{Path}/chat.team", admin, project), Cancel)).StatusCode);
        Assert.Equal(4L, await ScalarAsync<long>(superuser, Events, Cancel));
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Delete })
        {
            await ProblemAsync(await client.SendAsync(InProject(method, $"{Path}/chat.team", admin, project), Cancel), HttpStatusCode.NotFound, "realtime.room_rule_not_found");
        }

        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"{Path}/chat.team", admin, project, new { send = Users }), Cancel),
            HttpStatusCode.NotFound, "realtime.room_rule_not_found");
        Assert.Equal(4L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.audit_events WHERE action LIKE 'room_rule.%'", Cancel));
    }

    // covers: AC-8
    [Fact]
    public async Task An_idempotency_key_replays_a_create_and_a_delete_without_a_second_event()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Rules", Cancel);
        var superuser = postgres.SuperuserFor(owner);
        const string Events = "SELECT count(*) FROM core.outbox_events WHERE type LIKE 'room_rule.%'";

        HttpRequestMessage Keyed(HttpMethod method, string path, string key, object? body = null)
        {
            var request = InProject(method, path, admin, project, body);
            request.Headers.Add("Idempotency-Key", key);
            return request;
        }

        using var first = await client.SendAsync(Keyed(HttpMethod.Post, Path, "create-lobby", new { prefix = "lobby", join = AnyOne }), Cancel);
        var created = await JsonAsync(first, HttpStatusCode.Created, Cancel);
        using var again = await client.SendAsync(Keyed(HttpMethod.Post, Path, "create-lobby", new { prefix = "lobby", join = AnyOne }), Cancel);
        Assert.Equal(created.GetRawText(), (await JsonAsync(again, HttpStatusCode.Created, Cancel)).GetRawText());
        Assert.Equal("true", again.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.False(first.Headers.Contains("Idempotency-Replayed"));
        Assert.Equal(1L, await ScalarAsync<long>(superuser, Events, Cancel));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Keyed(HttpMethod.Delete, $"{Path}/lobby", "delete-lobby"), Cancel)).StatusCode);
        using var deletedAgain = await client.SendAsync(Keyed(HttpMethod.Delete, $"{Path}/lobby", "delete-lobby"), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, deletedAgain.StatusCode);
        Assert.Equal("true", deletedAgain.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal(2L, await ScalarAsync<long>(superuser, Events, Cancel));
    }

    // covers: AC-8
    [Fact]
    public async Task The_star_rule_works_in_the_path_and_bad_prefixes_and_principals_are_named()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Rules", Cancel);

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, Path, admin, project, new { prefix = "*", join = AnyOne }), Cancel), HttpStatusCode.Created, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"{Path}/*", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"{Path}/%2A", admin, project), Cancel), HttpStatusCode.OK, Cancel);

        foreach (var prefix in new[] { "", "a..b", "chat.*", "a b", new string('a', 65), "a.b.c.d.e.f.g.h.i" })
        {
            var problem = await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, Path, admin, project, new { prefix }), Cancel),
                HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Equal("invalid_format", FieldError(problem, "prefix"));
        }

        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"{Path}/a..b", admin, project), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");

        var principals = await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, Path, admin, project,
            new { prefix = "chat", join = BadJoin, send = BadSend }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("invalid_format", FieldError(principals, "join[1]"));
        Assert.Equal("invalid_format", FieldError(principals, "send[0]"));

        var many = await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, Path, admin, project,
            new { prefix = "chat", join = Enumerable.Range(0, 51).Select(i => $"label:l{i}").ToArray() }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("too_many", FieldError(many, "join"));
    }

    // covers: AC-8
    [Fact]
    public async Task Rules_page_by_prefix_and_a_project_holds_at_most_100()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Rules", Cancel);
        for (var i = 0; i < 100; i++)
        {
            await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, Path, admin, project, new { prefix = $"r{i:D3}" }), Cancel), HttpStatusCode.Created, Cancel);
        }

        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, Path, admin, project, new { prefix = "one.more" }), Cancel),
            HttpStatusCode.Conflict, "realtime.room_rule_limit");

        // A dry run checks the cap too, and stores nothing.
        await ProblemAsync(await client.SendAsync(DryRun(InProject(HttpMethod.Post, Path, admin, project, new { prefix = "one.more" })), Cancel),
            HttpStatusCode.Conflict, "realtime.room_rule_limit");

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, cursor is null ? $"{Path}?limit=30" : $"{Path}?limit=30&cursor={cursor}", admin, project), Cancel),
                HttpStatusCode.OK, Cancel);
            seen.AddRange(page.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("prefix").GetString()!));
            cursor = page.GetProperty("next_cursor").ValueKind == JsonValueKind.String ? Uri.EscapeDataString(page.GetProperty("next_cursor").GetString()!) : null;
        }
        while (cursor is not null);

        Assert.Equal(Enumerable.Range(0, 100).Select(i => $"r{i:D3}"), seen);
    }

    // covers: AC-8
    [Fact]
    public async Task A_dry_run_answers_like_a_real_call_and_writes_nothing()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Rules", Cancel);
        var superuser = postgres.SuperuserFor(owner);
        const string Rows = "SELECT count(*) FROM realtime.room_rules";

        var dry = await DryRunAsync(client, InProject(HttpMethod.Post, Path, admin, project, new { prefix = "chat", send = Staff }), 201);
        Assert.Equal(["label:staff"], Strings(dry.GetProperty("result").GetProperty("send")));
        Assert.Equal("room_rule.created", dry.GetProperty("effects").GetProperty("events")[0].GetProperty("type").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(superuser, Rows, Cancel));
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"{Path}/chat", admin, project), Cancel), HttpStatusCode.NotFound, "realtime.room_rule_not_found");

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, Path, admin, project, new { prefix = "chat" }), Cancel), HttpStatusCode.Created, Cancel);
        await DryRunAsync(client, InProject(HttpMethod.Patch, $"{Path}/chat", admin, project, new { send = Staff }), 200);
        var noChange = await DryRunAsync(client, InProject(HttpMethod.Patch, $"{Path}/chat", admin, project, new { send = Users }), 200);
        Assert.Empty(noChange.GetProperty("effects").GetProperty("events").EnumerateArray());
        await DryRunAsync(client, InProject(HttpMethod.Delete, $"{Path}/chat", admin, project), 204);
        var kept = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"{Path}/chat", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["users"], Strings(kept.GetProperty("send")));
        Assert.Equal(1L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.outbox_events WHERE type LIKE 'room_rule.%'", Cancel));
    }

    // covers: AC-9
    [Fact]
    public async Task Agents_read_with_realtime_read_and_change_rules_only_with_admin()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Rules", Cancel);
        var (_, reader) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["realtime.read"]);
        var (_, writer) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["realtime.read", "realtime.write"]);
        var (_, boss) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["realtime.read", "realtime.write", "admin"]);

        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, Path, boss, project, new { prefix = "chat" }), Cancel), HttpStatusCode.Created, Cancel);
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, Path, reader, project), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, $"{Path}/chat", reader, project), Cancel), HttpStatusCode.OK, Cancel);
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, Path, reader, project, new { prefix = "other" }), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");

        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, Path, writer, project, new { prefix = "other" }), Cancel), HttpStatusCode.Forbidden, "agent.approval_required");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, $"{Path}/chat", writer, project, new { join = Users }), Cancel), HttpStatusCode.Forbidden, "agent.approval_required");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Delete, $"{Path}/chat", writer, project), Cancel), HttpStatusCode.Forbidden, "agent.approval_required");

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(AsAgent(HttpMethod.Delete, $"{Path}/chat", boss, project), Cancel)).StatusCode);
    }

    // covers: AC-9
    [Fact]
    public async Task The_four_mcp_tools_run_through_the_api_with_its_checks()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Rules", Cancel);
        var (_, writer) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["realtime.read", "realtime.write"]);
        var (_, boss) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["realtime.read", "realtime.write", "admin"]);

        await using var plain = await host.McpAsync(writer, Cancel);
        var tools = (await plain.ListToolsAsync(cancellationToken: Cancel)).Where(t => t.Name.Contains("room_rule", StringComparison.Ordinal)).ToList();
        Assert.Equal(["create_room_rule", "delete_room_rule", "list_room_rules", "update_room_rule"], tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.True(tools.Single(t => t.Name == "create_room_rule").ProtocolTool.Annotations!.DestructiveHint);
        var refused = await plain.CallToolAsync("create_room_rule", new Dictionary<string, object?> { ["prefix"] = "chat" }, cancellationToken: Cancel);
        Assert.True(refused.IsError);
        Assert.Equal("agent.approval_required", refused.Structured().GetProperty("code").GetString());

        await using var mcp = await host.McpAsync(boss, Cancel);
        var created = await mcp.CallToolAsync("create_room_rule", new Dictionary<string, object?> { ["prefix"] = "chat", ["join"] = AnyOne }, cancellationToken: Cancel);
        Assert.False(created.IsError, created.Text());
        var updated = await mcp.CallToolAsync("update_room_rule", new Dictionary<string, object?> { ["prefix"] = "chat", ["send"] = Staff }, cancellationToken: Cancel);
        Assert.False(updated.IsError, updated.Text());
        var listed = await plain.CallToolAsync("list_room_rules", cancellationToken: Cancel);
        var rule = Assert.Single(listed.Structured().GetProperty("data").EnumerateArray());
        Assert.Equal(["label:staff"], Strings(rule.GetProperty("send")));
        var deleted = await mcp.CallToolAsync("delete_room_rule", new Dictionary<string, object?> { ["prefix"] = "chat" }, cancellationToken: Cancel);
        Assert.False(deleted.IsError, deleted.Text());
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"{Path}/chat", admin, project), Cancel), HttpStatusCode.NotFound, "realtime.room_rule_not_found");
    }

    // covers: AC-8
    [Fact]
    public async Task Rules_stay_in_their_project_and_leave_with_it()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var x = await client.CreateProjectIdAsync(admin, "X", Cancel);
        var y = await client.CreateProjectIdAsync(admin, "Y", Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, Path, admin, x, new { prefix = "chat" }), Cancel), HttpStatusCode.Created, Cancel);
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"{Path}/chat", admin, y), Cancel), HttpStatusCode.NotFound, "realtime.room_rule_not_found");
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, Path, admin, y, new { prefix = "chat" }), Cancel), HttpStatusCode.Created, Cancel);

        // project.deleted: the consumer queues realtime.forget_project, which removes the project's rules.
        await host.Consumers().RunConsumerOnceAsync("realtime_projects", Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{x}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("realtime_projects", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        var superuser = postgres.SuperuserFor(owner);
        Assert.Equal(1L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM realtime.room_rules", Cancel));
    }

    private static async Task<JsonElement> DryRunAsync(HttpClient client, HttpRequestMessage request, int status)
    {
        var body = await JsonAsync(await client.SendAsync(DryRun(request), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(body.GetProperty("dry_run").GetBoolean());
        Assert.Equal(status, body.GetProperty("status").GetInt32());
        return body;
    }

    private static HttpRequestMessage DryRun(HttpRequestMessage request)
    {
        request.Headers.Add("Orvano-Dry-Run", "true");
        return request;
    }

    private static string[] Strings(JsonElement array) => [.. array.EnumerateArray().Select(e => e.GetString()!)];

    private static string? FieldError(JsonElement problem, string field) =>
        problem.GetProperty("errors").EnumerateArray().FirstOrDefault(e => e.GetProperty("field").GetString() == field) is { ValueKind: JsonValueKind.Object } error
            ? error.GetProperty("code").GetString()
            : null;
}
