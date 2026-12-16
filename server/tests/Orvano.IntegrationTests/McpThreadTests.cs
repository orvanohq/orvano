// Tool arguments are written inline so each call reads as the agent sends it.
#pragma warning disable CA1861

using System.Net;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The thread of spec 0035: a real MCP client creates a table, is refused its rules, a person applies, it writes and reads rows.</summary>
public sealed class McpThreadTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-1, AC-4, AC-5, AC-7, AC-8, AC-9, AC-10, AC-12, AC-14
    [Fact]
    public async Task A_coding_agent_creates_a_table_a_person_opens_it_and_the_agent_writes_and_reads_rows()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);

        await using var mcp = await host.McpAsync(token, Cancel);
        Assert.Equal("orvano", mcp.ServerInfo!.Name);
        // The handshake went through server/discover, so the helper's unbounded probe never stands in for initialize.
        Assert.Equal("2026-07-28", mcp.NegotiatedProtocolVersion);
        Assert.DoesNotContain("+", mcp.ServerInfo!.Version, StringComparison.Ordinal);
        Assert.Contains("get_project_overview", mcp.ServerInstructions ?? "", StringComparison.Ordinal);

        var tools = await mcp.ListToolsAsync(cancellationToken: Cancel);
        Assert.Equal(["apply_migration", "create_database", "create_database_backup", "describe_schema", "generate_types", "get_doc", "get_project_overview", "get_project_usage", "get_skill", "insert_rows", "list_database_backups", "list_databases", "list_pending_approvals", "plan_migration", "query_rows", "request_database_delete", "search_docs", "set_table_permissions"],
            tools.Select(t => t.Name).Order(StringComparer.Ordinal));

        var overview = await mcp.CallToolAsync("get_project_overview", cancellationToken: Cancel);
        Assert.False(overview.IsError, overview.Text());
        Assert.Equal(project, overview.Structured().GetProperty("project").GetProperty("id").GetString());

        var operations = new object[]
        {
            new { type = "create_table", table = "todos" },
            new { type = "add_column", table = "todos", column = "title", column_type = "text", required = true },
            new { type = "add_column", table = "todos", column = "done", column_type = "boolean", required = true, @default = false },
        };
        var dry = await mcp.CallToolAsync("plan_migration", new Dictionary<string, object?> { ["database"] = "default", ["operations"] = operations, ["dry_run"] = true }, cancellationToken: Cancel);
        Assert.False(dry.IsError, dry.Text());
        Assert.Empty(await ColumnAsync(owner, "SELECT id::text FROM db_meta.migrations", Cancel));

        var plan = await mcp.CallToolAsync("plan_migration", new Dictionary<string, object?> { ["database"] = "default", ["description"] = "Add todos", ["operations"] = operations },
            cancellationToken: Cancel);
        Assert.False(plan.IsError, plan.Text());
        var applied = await mcp.CallToolAsync("apply_migration", new Dictionary<string, object?> { ["database"] = "default", ["migration_id"] = plan.Structured().GetProperty("id").GetString() },
            cancellationToken: Cancel);
        Assert.False(applied.IsError, applied.Text());

        // A rules plan is the agent's to propose and a person's to apply.
        var rules = await mcp.CallToolAsync("set_table_permissions", new Dictionary<string, object?>
        {
            ["database"] = "default",
            ["table"] = "todos",
            ["read"] = new[] { "guests" },
            ["create"] = new[] { "guests" },
            ["update"] = new[] { "guests" },
        }, cancellationToken: Cancel);
        Assert.False(rules.IsError, rules.Text());
        var rulesId = rules.Structured().GetProperty("id").GetString()!;
        var waits = await mcp.CallToolAsync("apply_migration", new Dictionary<string, object?> { ["database"] = "default", ["migration_id"] = rulesId }, cancellationToken: Cancel);
        Assert.False(waits.IsError, waits.Text());
        Assert.StartsWith("apr_", waits.Structured().GetProperty("pending_approval").GetProperty("id").GetString(), StringComparison.Ordinal);
        var confirm = rules.Structured().GetProperty("confirm").EnumerateArray().Select(c => c.GetString()!).ToArray();
        await JsonAsync(await client.ApplyAsync(admin, project, rulesId, confirm), HttpStatusCode.OK, Cancel);

        var inserted = await mcp.CallToolAsync("insert_rows", new Dictionary<string, object?>
        {
            ["database"] = "default",
            ["table"] = "todos",
            ["rows"] = new[] { new { title = "Ship MCP" }, new { title = "Write docs" } },
        }, cancellationToken: Cancel);
        Assert.False(inserted.IsError, inserted.Text());

        var rows = await mcp.CallToolAsync("query_rows", new Dictionary<string, object?> { ["database"] = "default", ["table"] = "todos", ["filter"] = "done.eq.false", ["sort"] = "title" },
            cancellationToken: Cancel);
        Assert.False(rows.IsError, rows.Text());
        Assert.Equal(["Ship MCP", "Write docs"], rows.Structured().GetProperty("data").EnumerateArray().Select(r => r.GetProperty("title").GetString()));

        var schema = await mcp.CallToolAsync("describe_schema", new Dictionary<string, object?> { ["database"] = "default" }, cancellationToken: Cancel);
        Assert.Contains(schema.Structured().GetProperty("tables").EnumerateArray(), t => t.GetProperty("name").GetString() == "todos");

        // generate_types answers feature 37's file from the live schema (AC-13).
        var types = await mcp.CallToolAsync("generate_types", new Dictionary<string, object?> { ["database"] = "default", ["lang"] = "ts" }, cancellationToken: Cancel);
        Assert.False(types.IsError, types.Text());
        Assert.Equal("orvano-types.ts", types.Structured().GetProperty("file_name").GetString());
        Assert.Contains("todos", types.Structured().GetProperty("content").GetString(), StringComparison.Ordinal);

        var audit = await ColumnAsync(owner, "SELECT action || ' ' || actor_type || ' ' || coalesce(actor_name, '-') FROM core.audit_events WHERE action IN ('migration.planned', 'migration.applied', 'db.row.created') ORDER BY occurred_at, id", Cancel);
        Assert.Contains("migration.planned agent Claude Code", audit);
        Assert.Contains("migration.applied agent Claude Code", audit);
        Assert.Contains("migration.applied account " + Name, audit);
        Assert.Equal(2, audit.Count(a => a == "db.row.created agent Claude Code"));
    }
}
