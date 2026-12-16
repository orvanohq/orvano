// Request bodies are written inline so each test reads as the call it makes.
#pragma warning disable CA1861

using System.Net;
using System.Text.Json;
using Orvano.Modules.Ai.Overview;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The two operations spec 0035 adds: <c>project.get_overview</c> (AC-11) and <c>table.plan_rules</c> (AC-12).</summary>
public sealed class McpOperationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static List<string?> Steps(JsonElement overview) => [.. overview.GetProperty("next_steps").EnumerateArray().Select(s => s.GetString())];

    // covers: AC-11
    [Fact]
    public async Task The_overview_tells_each_caller_who_it_is_what_it_may_do_and_what_the_tables_are()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        var (readerBody, reader) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read"]);
        var (_, writer) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.write"], name: "Writer", dryRunOnly: true);
        var (_, boss) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["admin", "database.read", "database.write"], name: "Boss");

        var empty = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/project/overview", reader), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(("Store", project), (empty.GetProperty("project").GetProperty("name").GetString(), empty.GetProperty("project").GetProperty("id").GetString()));
        var caller = empty.GetProperty("caller");
        Assert.Equal("agent", caller.GetProperty("type").GetString());
        Assert.Equal(readerBody.GetProperty("id").GetString(), caller.GetProperty("id").GetString());
        Assert.Equal(("Claude Code", "admin"), (caller.GetProperty("name").GetString(), caller.GetProperty("role").GetString()));
        Assert.Equal(["database.read"], caller.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()));
        Assert.False(caller.GetProperty("dry_run_only").GetBoolean());
        Assert.Equal(readerBody.GetProperty("expires_at").GetDateTimeOffset(), caller.GetProperty("expires_at").GetDateTimeOffset());
        var urls = empty.GetProperty("urls");
        Assert.Equal(OrvanoAppFactory.TestPublicUrl + "/v1", urls.GetProperty("api").GetString());
        Assert.Equal(OrvanoAppFactory.TestPublicUrl + "/mcp", urls.GetProperty("mcp").GetString());
        Assert.Equal($"{OrvanoAppFactory.TestPublicUrl}/console/project/overview/?project={project}", urls.GetProperty("console").GetString());
        var only = Assert.Single(empty.GetProperty("databases").EnumerateArray());
        Assert.Equal(("default", "postgres", 0), (only.GetProperty("name").GetString(), only.GetProperty("type").GetString(), only.GetProperty("version").GetInt32()));
        Assert.Equal(JsonValueKind.Null, only.GetProperty("updated_at").ValueKind);
        Assert.Equal([OverviewHints.NoTables, OverviewHints.Guest, OverviewHints.CannotWrite], Steps(empty));

        await client.MigrateAsync(admin, project, CreateTable("todos"), AddColumn("todos", "title", "text"),
            Op("set_rules", "todos", new { rules = new { read = new[] { "guests" }, create = Array.Empty<string>(), update = Array.Empty<string>(), delete = Array.Empty<string>() } }));
        var full = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/project/overview", reader), Cancel), HttpStatusCode.OK, Cancel);
        var table = Assert.Single(full.GetProperty("databases")[0].GetProperty("tables").EnumerateArray());
        Assert.Equal("todos", table.GetProperty("name").GetString());
        Assert.Equal("title", table.GetProperty("columns").EnumerateArray().Last().GetString());
        Assert.Contains("id", table.GetProperty("columns").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(["guests"], table.GetProperty("rules").GetProperty("read").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal(0, table.GetProperty("rules").GetProperty("delete").GetArrayLength());
        Assert.Equal([OverviewHints.ReadTables, OverviewHints.Guest, OverviewHints.CannotWrite], Steps(full));

        // Without database.read the database stays hidden; admin alone does not count.
        var dry = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/project/overview", writer), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(JsonValueKind.Null, dry.GetProperty("databases").ValueKind);
        Assert.True(dry.GetProperty("caller").GetProperty("dry_run_only").GetBoolean());
        Assert.Equal([OverviewHints.Guest, OverviewHints.DryRunOnly], Steps(dry));
        var bossView = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/project/overview", boss), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal([OverviewHints.ReadTables], Steps(bossView));

        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/project/overview", reader, other), Cancel), HttpStatusCode.Forbidden, "project.mismatch");

        // A person, a viewer included, gets the same overview without agent fields.
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        var person = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/project/overview", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        var who = person.GetProperty("caller");
        Assert.Equal(("account", viewer.AccountId, "viewer"), (who.GetProperty("type").GetString(), who.GetProperty("id").GetString(), who.GetProperty("role").GetString()));
        Assert.Equal(JsonValueKind.Null, who.GetProperty("scopes").ValueKind);
        Assert.Equal(JsonValueKind.Null, who.GetProperty("expires_at").ValueKind);
        Assert.Equal([OverviewHints.ReadTables], Steps(person));

        var (off, _, offAdmin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Ai:Mcp:Enabled"] = "false" });
        await using var _o = off;
        using var offClient = off.Client();
        var offProject = await offClient.CreateProjectIdAsync(offAdmin, "Off", Cancel);
        var offView = await JsonAsync(await offClient.SendAsync(InProject(HttpMethod.Get, "/v1/project/overview", offAdmin, offProject), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(JsonValueKind.Null, offView.GetProperty("urls").GetProperty("mcp").ValueKind);
    }

    // covers: AC-12
    [Fact]
    public async Task Plan_rules_plans_one_set_rules_operation_and_applies_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("todos"), AddColumn("todos", "title", "text"));

        using var created = await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/default/tables/todos/rules", admin, project,
            new { read = new[] { "users", "guests" }, create = new[] { "users" }, description = "Open todos" }), Cancel);
        var plan = await JsonAsync(created, HttpStatusCode.Created, Cancel);
        var id = plan.GetProperty("id").GetString();
        Assert.Equal($"/v1/db/default/migrations/{id}", created.Headers.Location!.OriginalString);
        Assert.Equal("Open todos", plan.GetProperty("description").GetString());
        var operation = Assert.Single(plan.GetProperty("operations").EnumerateArray());
        Assert.Equal(("set_rules", "todos"), (operation.GetProperty("type").GetString(), operation.GetProperty("table").GetString()));
        Assert.Equal(["guests", "users"], operation.GetProperty("rules").GetProperty("read").EnumerateArray().Select(s => s.GetString()).Order(StringComparer.Ordinal));
        var schema = await client.SchemaAsync(admin, project);
        Assert.Equal(0, schema.GetProperty("tables")[0].GetProperty("rules").GetProperty("read").GetArrayLength());

        var none = await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/default/tables/todos/rules", admin, project, new { description = "Nothing" }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("Send at least one of read, create, update or delete.", none.GetProperty("errors")[0].GetProperty("detail").GetString());

        var missing = await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/default/tables/ghosts/rules", admin, project, new { read = new[] { "users" } }), Cancel),
            HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        Assert.Contains("table_not_found", missing.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("\"table\"", missing.GetRawText(), StringComparison.Ordinal);

        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/default/tables/todos/rules", viewer, project, new { read = new[] { "users" } }), Cancel),
            HttpStatusCode.Forbidden, "auth.role_required");

        var before = await ColumnAsync(owner, "SELECT id::text FROM db_meta.migrations", Cancel);
        using var dry = InProject(HttpMethod.Post, "/v1/db/default/tables/todos/rules", admin, project, new { read = new[] { "users" } });
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var envelope = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(envelope.GetProperty("dry_run").GetBoolean());
        Assert.Equal(before, await ColumnAsync(owner, "SELECT id::text FROM db_meta.migrations", Cancel));
    }
}
