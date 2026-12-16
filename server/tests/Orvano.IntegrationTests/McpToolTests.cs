// Tool arguments are written inline so each call reads as the agent sends it.
#pragma warning disable CA1861

using ModelContextProtocol;
using ModelContextProtocol.Client;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>How a tool call behaves (spec 0035, AC-6 to AC-10): scopes, arguments, results, dry runs, idempotency and the destructive refusal.</summary>
public sealed class McpToolTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object[] Todos =
    [
        new { type = "create_table", table = "todos" },
        new { type = "add_column", table = "todos", column = "title", column_type = "text", required = true },
    ];

    private static Task<ModelContextProtocol.Protocol.CallToolResult> CallAsync(McpClient mcp, string tool, Dictionary<string, object?>? arguments = null) =>
        mcp.CallToolAsync(tool, arguments, cancellationToken: Cancel).AsTask();

    private static string CodeOf(ModelContextProtocol.Protocol.CallToolResult result)
    {
        Assert.True(result.IsError, result.Text());
        return result.Structured().GetProperty("code").GetString()!;
    }

    // covers: AC-6, AC-7, AC-8
    [Fact]
    public async Task A_read_token_sees_only_read_tools_and_bad_arguments_are_refused_before_anything_runs()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, reader) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read"]);
        var (_, writer) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"], name: "Writer");

        await using var read = await host.McpAsync(reader, Cancel);
        var listed = await read.ListToolsAsync(cancellationToken: Cancel);
        Assert.Equal(["describe_schema", "generate_types", "get_doc", "get_project_overview", "get_project_usage", "get_skill", "list_database_backups", "list_databases", "list_pending_approvals", "query_rows", "search_docs"], listed.Select(t => t.Name));
        var apply = Assert.Single((await (await host.McpAsync(writer, Cancel)).ListToolsAsync(cancellationToken: Cancel)), t => t.Name == "apply_migration");
        Assert.True(apply.ProtocolTool.Annotations!.DestructiveHint);
        Assert.False(apply.ProtocolTool.Annotations.ReadOnlyHint);
        Assert.Null(apply.ProtocolTool.OutputSchema);

        // A tool outside the token's scopes is still dispatched, and refused by the pipeline.
        Assert.Equal("auth.scope_required", CodeOf(await CallAsync(read, "insert_rows", new() { ["database"] = "default", ["table"] = "todos", ["rows"] = new[] { new { title = "x" } } })));
        var unknown = await Assert.ThrowsAsync<McpProtocolException>(() => CallAsync(read, "drop_everything"));
        Assert.Equal(McpErrorCode.InvalidParams, unknown.ErrorCode);
        Assert.Contains("Unknown tool: drop_everything", unknown.Message, StringComparison.Ordinal);

        await using var write = await host.McpAsync(writer, Cancel);
        foreach (var (tool, arguments, field) in new (string, Dictionary<string, object?>, string)[]
        {
            ("plan_migration", new() { ["database"] = "default", ["operations"] = Todos, ["colour"] = "red" }, "colour"),
            ("plan_migration", new() { ["database"] = "default", ["description"] = "No operations" }, "operations"),
            ("plan_migration", new() { ["database"] = "default", ["operations"] = Todos, ["dry_run"] = "yes" }, "dry_run"),
            ("plan_migration", new() { ["database"] = "default", ["operations"] = Todos, ["idempotency_key"] = "" }, "idempotency_key"),
            ("query_rows", new() { ["database"] = "default", ["table"] = ".." }, "table"),
            ("query_rows", new() { ["database"] = "default", ["table"] = "%2e%2e" }, "table"),
            ("query_rows", new() { ["database"] = "default", ["table"] = "a/b" }, "table"),
            ("query_rows", new() { ["database"] = "default", ["table"] = "todos", ["limit"] = null }, "limit"),
        })
        {
            var refused = await CallAsync(write, tool, arguments);
            Assert.Equal("mcp.argument_invalid", CodeOf(refused));
            Assert.Contains(field, refused.Text(), StringComparison.Ordinal);
        }

        Assert.Empty(await ColumnAsync(owner, "SELECT id::text FROM db_meta.migrations", Cancel));

        // A field error of the operation comes back as one line per field.
        var invalid = await CallAsync(write, "plan_migration", new() { ["database"] = "default", ["operations"] = new[] { new { type = "add_column", table = "todos" } } });
        Assert.Equal("request.validation_failed", CodeOf(invalid));
        Assert.Contains("\nbody.operations[0].", invalid.Text(), StringComparison.Ordinal);
        Assert.Contains("\nRequest ID: req_", invalid.Text(), StringComparison.Ordinal);
    }

    // covers: AC-7, AC-8, AC-9
    [Fact]
    public async Task Every_changing_tool_dry_runs_and_an_idempotency_key_replays_whatever_the_argument_order()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("notes"), AddColumn("notes", "body", "text"));
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write", "admin"]);
        var (_, dryOnly) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write", "admin"], name: "Dry", dryRunOnly: true);
        var migrations = await ColumnAsync(owner, "SELECT id::text FROM db_meta.migrations", Cancel);
        var audit = await ColumnAsync(owner, "SELECT id::text FROM core.audit_events", Cancel);

        await using var mcp = await host.McpAsync(token, Cancel);
        var planned = await CallAsync(mcp, "plan_migration", new() { ["database"] = "default", ["operations"] = Todos });
        var plannedId = planned.Structured().GetProperty("id").GetString()!;
        migrations = await ColumnAsync(owner, "SELECT id::text FROM db_meta.migrations", Cancel);
        audit = await ColumnAsync(owner, "SELECT id::text FROM core.audit_events", Cancel);

        await using var dry = await host.McpAsync(dryOnly, Cancel);
        foreach (var (tool, arguments) in new (string, Dictionary<string, object?>)[]
        {
            ("plan_migration", new() { ["database"] = "default", ["operations"] = Todos }),
            ("apply_migration", new() { ["database"] = "default", ["migration_id"] = plannedId }),
            ("insert_rows", new() { ["database"] = "default", ["table"] = "notes", ["rows"] = new[] { new { body = "x" } } }),
            ("set_table_permissions", new() { ["database"] = "default", ["table"] = "notes", ["read"] = new[] { "guests" } }),
        })
        {
            var refused = await CallAsync(dry, tool, arguments);
            Assert.Equal("agent_token.dry_run_only", CodeOf(refused));
            Assert.Contains("Hint: Call the tool again with dry_run set to true.", refused.Text(), StringComparison.Ordinal);

            foreach (var caller in new[] { dry, mcp })
            {
                var envelope = await CallAsync(caller, tool, new Dictionary<string, object?>(arguments) { ["dry_run"] = true });
                Assert.False(envelope.IsError, envelope.Text());
                Assert.True(envelope.Structured().GetProperty("dry_run").GetBoolean());
            }
        }

        Assert.Equal(migrations, await ColumnAsync(owner, "SELECT id::text FROM db_meta.migrations", Cancel));
        Assert.Equal(audit, await ColumnAsync(owner, "SELECT id::text FROM core.audit_events", Cancel));
        Assert.Empty(await ColumnAsync(owner, $"SELECT 1::text FROM information_schema.tables WHERE table_name = 'todos'", Cancel));
        Assert.Empty(await ColumnAsync(owner, "SELECT 1::text FROM core.outbox_events WHERE type LIKE 'db.row.%'", Cancel));

        var first = await CallAsync(mcp, "plan_migration", new() { ["database"] = "default", ["idempotency_key"] = "plan-1", ["description"] = "Todos", ["operations"] = Todos });
        var again = await CallAsync(mcp, "plan_migration", new() { ["database"] = "default", ["operations"] = Todos, ["description"] = "Todos", ["idempotency_key"] = "plan-1" });
        Assert.False(again.IsError, again.Text());
        Assert.Equal(first.Structured().GetProperty("id").GetString(), again.Structured().GetProperty("id").GetString());
        Assert.DoesNotContain("Replayed:", first.Text(), StringComparison.Ordinal);
        Assert.EndsWith("\nReplayed: this is the answer of an earlier call with the same idempotency_key.", again.Text(), StringComparison.Ordinal);
        var reused = await CallAsync(mcp, "plan_migration", new() { ["database"] = "default", ["idempotency_key"] = "plan-1", ["description"] = "Other", ["operations"] = Todos });
        Assert.Equal("idempotency.key_reused", CodeOf(reused));
        Assert.Contains("Hint: This idempotency_key was used with other arguments.", reused.Text(), StringComparison.Ordinal);
    }

    // covers: AC-8, AC-10
    [Fact]
    public async Task A_destructive_plan_waits_for_a_person_for_every_agent_an_admin_token_applies_rules_and_big_reads_are_capped()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("notes"), AddColumn("notes", "body", "text"), AddColumn("notes", "extra", "text"));
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write", "admin"]);
        await using var mcp = await host.McpAsync(token, Cancel);

        var drop = await CallAsync(mcp, "plan_migration", new() { ["database"] = "default", ["operations"] = new[] { Op("drop_column", "notes", new { column = "extra" }) } });
        var dropId = drop.Structured().GetProperty("id").GetString()!;
        var waits = await CallAsync(mcp, "apply_migration", new() { ["database"] = "default", ["migration_id"] = dropId, ["confirm"] = drop.Structured().GetProperty("confirm") });
        Assert.False(waits.IsError, waits.Text());
        Assert.Equal("pending", waits.Structured().GetProperty("pending_approval").GetProperty("status").GetString());
        Assert.Equal("planned", waits.Structured().GetProperty("status").GetString());
        Assert.Equal(["extra"], await ColumnAsync(owner, "SELECT a.attname::text FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid WHERE c.relname = 'notes' AND a.attname = 'extra' AND NOT a.attisdropped", Cancel));

        var rules = await CallAsync(mcp, "set_table_permissions", new() { ["database"] = "default", ["table"] = "notes", ["read"] = new[] { "guests" } });
        var applied = await CallAsync(mcp, "apply_migration", new()
        {
            ["database"] = "default",
            ["migration_id"] = rules.Structured().GetProperty("id").GetString(),
            ["confirm"] = rules.Structured().GetProperty("confirm"),
        });
        Assert.False(applied.IsError, applied.Text());

        // 150 rows of 2,000 characters make a page well over the 256 KiB cap of a read tool; the write itself is never capped.
        var text = new string('n', 2_000);
        var inserted = await CallAsync(mcp, "insert_rows", new() { ["database"] = "default", ["table"] = "notes", ["rows"] = Enumerable.Range(0, 150).Select(_ => new { body = text }).ToArray() });
        Assert.False(inserted.IsError, inserted.Text());
        var big = await CallAsync(mcp, "query_rows", new() { ["database"] = "default", ["table"] = "notes", ["limit"] = 200 });
        Assert.Equal("mcp.result_too_large", CodeOf(big));
        Assert.Contains("Hint: Ask for less: use select, filter or a smaller limit.", big.Text(), StringComparison.Ordinal);
        Assert.DoesNotContain(text, big.Text(), StringComparison.Ordinal);
        var small = await CallAsync(mcp, "query_rows", new() { ["database"] = "default", ["table"] = "notes", ["limit"] = 5, ["select"] = "id" });
        Assert.False(small.IsError, small.Text());
    }
}
