// Tool arguments are written inline so each call reads as the agent sends it.
#pragma warning disable CA1861

using System.Net;
using System.Text;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0067, AC-9, AC-15 and AC-16: every tool of the table through the real MCP client, by scope, by the issuer's live
/// role, as a dry run only token and as a dry run; and a secret scan over a whole session with planted secrets.
/// </summary>
public sealed class McpToolMatrixTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] AllScopes =
    [
        ApiScopes.AuthRead, ApiScopes.AuthWrite, ApiScopes.EmailRead, ApiScopes.EmailWrite, ApiScopes.FunctionsRead, ApiScopes.FunctionsWrite,
        ApiScopes.LogsRead, ApiScopes.StorageRead, ApiScopes.StorageWrite, ApiScopes.WebhooksRead, ApiScopes.WebhooksWrite, ApiScopes.DatabaseRead,
        ApiScopes.DatabaseWrite, "admin",
    ];

    /// <summary>The tool, the scope it needs, whether it changes something, and arguments that work in the project <see cref="SetUpAsync"/> makes.</summary>
    private sealed record ToolCase(string Tool, string Scope, bool Changes, Dictionary<string, object?> Arguments);

    private static List<ToolCase> Cases(string requestId) =>
    [
        new("list_users", ApiScopes.AuthRead, false, []),
        new("create_test_user", ApiScopes.AuthWrite, true, new() { ["email"] = "tester@example.com", ["labels"] = new[] { "test" } }),
        new("get_auth_config", ApiScopes.AuthRead, false, []),
        new("configure_auth", ApiScopes.AuthWrite, true, new() { ["sign_up"] = false }),
        new("delete_bucket", ApiScopes.StorageWrite, true, new() { ["bucket"] = "photos" }),
        new("delete_function", ApiScopes.FunctionsWrite, true, new() { ["function"] = "hello" }),
        new("create_webhook", ApiScopes.WebhooksWrite, true, new() { ["url"] = "https://hooks.example.com/agent", ["events"] = new[] { "*" } }),
        new("list_email_templates", ApiScopes.EmailRead, false, []),
        new("create_email_template", ApiScopes.EmailWrite, true, new() { ["key"] = "agent", ["name"] = "Agent", ["subject"] = "Hi", ["text"] = "Hi {{email}}" }),
        new("send_test_email", ApiScopes.EmailWrite, true, new() { ["key"] = "welcome" }),
        new("get_logs", ApiScopes.LogsRead, false, []),
        new("explain_error", ApiScopes.LogsRead, false, new() { ["request_id"] = requestId }),
    ];

    private static Task<CallToolResult> CallAsync(McpClient mcp, string tool, Dictionary<string, object?> arguments) =>
        mcp.CallToolAsync(tool, arguments, cancellationToken: Cancel).AsTask();

    private static string CodeOf(CallToolResult result)
    {
        Assert.True(result.IsError, result.Text());
        return result.Structured().GetProperty("code").GetString()!;
    }

    // covers: AC-15, AC-16
    [Fact]
    public async Task Every_new_tool_is_capped_by_scope_live_role_and_dry_run_only_and_a_dry_run_writes_nothing()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var (project, requestId) = await SetUpAsync(host, client, admin);
        var cases = Cases(requestId);

        // Scope: a token holding every other scope (admin included) neither sees the tool nor may call it.
        foreach (var group in cases.GroupBy(c => c.Scope))
        {
            var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [.. AllScopes.Where(s => s != group.Key)], name: $"No {group.Key}");
            await using var mcp = await host.McpAsync(token, Cancel);
            var listed = (await mcp.ListToolsAsync(cancellationToken: Cancel)).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var tool in group)
            {
                Assert.DoesNotContain(tool.Tool, listed);
                Assert.Equal("auth.scope_required", CodeOf(await CallAsync(mcp, tool.Tool, tool.Arguments)));
            }
        }

        // Dry run only: every changing tool is refused without dry_run and answers the envelope with it.
        var (_, dryOnly) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: AllScopes, name: "Dry", dryRunOnly: true);
        var events = await ColumnAsync(owner, "SELECT id::text FROM core.outbox_events", Cancel);
        var audit = await ColumnAsync(owner, "SELECT id::text FROM core.audit_events", Cancel);
        await using (var dry = await host.McpAsync(dryOnly, Cancel))
        {
            Assert.Equal([.. cases.Select(c => c.Tool).Order(StringComparer.Ordinal)],
                (await dry.ListToolsAsync(cancellationToken: Cancel)).Select(t => t.Name).Where(n => cases.Any(c => c.Tool == n)).Order(StringComparer.Ordinal));
            foreach (var tool in cases.Where(c => c.Changes))
            {
                Assert.Equal("agent_token.dry_run_only", CodeOf(await CallAsync(dry, tool.Tool, tool.Arguments)));
                var envelope = await CallAsync(dry, tool.Tool, new Dictionary<string, object?>(tool.Arguments) { ["dry_run"] = true });
                Assert.False(envelope.IsError, $"{tool.Tool}: {envelope.Text()}");
                Assert.True(envelope.Structured().GetProperty("dry_run").GetBoolean(), tool.Tool);
            }

            foreach (var tool in cases.Where(c => !c.Changes))
            {
                var read = await CallAsync(dry, tool.Tool, tool.Arguments);
                Assert.False(read.IsError, $"{tool.Tool}: {read.Text()}");
            }
        }

        Assert.Equal(events, await ColumnAsync(owner, "SELECT id::text FROM core.outbox_events", Cancel));
        Assert.Equal(audit, await ColumnAsync(owner, "SELECT id::text FROM core.audit_events", Cancel));

        // A full token's deletes only ask; nothing is deleted without a person's approve.
        var (_, full) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: AllScopes, name: "Full");
        await using (var mcp = await host.McpAsync(full, Cancel))
        {
            foreach (var tool in new[] { "delete_bucket", "delete_function" })
            {
                var asked = await CallAsync(mcp, tool, cases.Single(c => c.Tool == tool).Arguments);
                Assert.Equal("pending", asked.Structured().GetProperty("pending_approval").GetProperty("status").GetString());
            }

            var drop = await CallAsync(mcp, "plan_migration", new() { ["database"] = "default", ["operations"] = new[] { new { type = "drop_table", table = "notes" } } });
            var waits = await CallAsync(mcp, "apply_migration", new() { ["database"] = "default", ["migration_id"] = drop.Structured().GetProperty("id").GetString(), ["confirm"] = new[] { "notes" } });
            Assert.Equal("pending", waits.Structured().GetProperty("pending_approval").GetProperty("status").GetString());
        }

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.buckets", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM functions.functions", Cancel));
        Assert.Single(await ColumnAsync(owner, "SELECT 1::text FROM pg_tables WHERE tablename = 'notes'", Cancel));

        // The issuer's live role: demoted to viewer, every changing tool is refused and every read still answers.
        var (member, second) = await host.JoinAsync(admin, "admin", Cancel);
        var (_, issued) = await client.IssueAgentTokenAsync(second, project, Cancel, scopes: AllScopes, name: "Second");
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/members/{member}", admin, project, new { role = "viewer" }), Cancel), HttpStatusCode.OK, Cancel);
        await using (var demoted = await host.McpAsync(issued, Cancel))
        {
            foreach (var tool in cases)
            {
                var result = await CallAsync(demoted, tool.Tool, tool.Arguments);
                if (tool.Changes)
                {
                    Assert.Equal("auth.role_required", CodeOf(result));
                }
                else
                {
                    Assert.False(result.IsError, $"{tool.Tool}: {result.Text()}");
                }
            }
        }

        // Removed from the organization, the issuer's token no longer gets in.
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/members/{member}", admin, project), Cancel)).StatusCode);
        using var gone = await client.SendAsync(McpRaw.Post(issued), Cancel);
        Assert.Equal(HttpStatusCode.Unauthorized, gone.StatusCode);
    }

    // covers: AC-9
    [Fact]
    public async Task No_tool_answer_of_a_whole_session_holds_a_planted_secret()
    {
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var (project, requestId) = await SetUpAsync(host, client, admin);

        // Secrets an agent must never read: a function secret, a webhook's signing secret, the SMTP password, a key and other agents' tokens.
        const string FunctionSecret = "plant-function-secret-4f9c";
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/secrets", admin, project, new { name = "PLANTED", value = FunctionSecret }), Cancel),
            HttpStatusCode.OK, Cancel);
        var hook = await client.CreateWebhookAsync(admin, project, "https://hooks.example.com/person", ["*"]);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.StorageRead]);
        var (_, other) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.DatabaseRead], name: "Other");
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: AllScopes, name: "Scanner");
        string[] planted = [FunctionSecret, hook.GetProperty("secret").GetString()!, SmtpPassword, key, other, token];

        var answers = new StringBuilder();
        await using (var mcp = await host.McpAsync(token, Cancel))
        {
            foreach (var tool in Cases(requestId))
            {
                Record(answers, await CallAsync(mcp, tool.Tool, tool.Arguments));
            }

            foreach (var (tool, arguments) in new (string, Dictionary<string, object?>)[]
            {
                ("list_secrets", []), ("list_webhooks", []), ("get_project_overview", []), ("list_pending_approvals", []), ("list_functions", []),
                ("create_webhook", new() { ["url"] = "https://hooks.example.com/second", ["events"] = new[] { "*" } }),
                ("send_test_webhook", new() { ["webhook_id"] = hook.GetProperty("id").GetString() }),
                ("list_webhook_messages", new() { ["webhook_id"] = hook.GetProperty("id").GetString() }),
            })
            {
                Record(answers, await CallAsync(mcp, tool, arguments));
            }

            await host.FlushLogsAsync();
            Record(answers, await CallAsync(mcp, "get_logs", []));
        }

        var text = answers.ToString();
        Assert.Contains("PLANTED", text, StringComparison.Ordinal);
        foreach (var secret in planted)
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("whsec_", text, StringComparison.Ordinal);
    }

    private const string SmtpPassword = "plant-smtp-password-7d21";

    private static void Record(StringBuilder answers, CallToolResult result)
    {
        answers.AppendLine(result.Text());
        if (result.StructuredContent is { } structured)
        {
            answers.AppendLine(structured.ToString());
        }
    }

    /// <summary>
    /// A project with a bucket <c>photos</c>, a function <c>hello</c>, a table <c>notes</c>, a template <c>welcome</c>,
    /// project SMTP settings and one failed agent request in the logs; answers the project and that request's ID.
    /// </summary>
    private static async Task<(string Project, string RequestId)> SetUpAsync(OrvanoAppFactory host, HttpClient client, TestSession admin)
    {
        var project = await client.CreateProjectIdAsync(admin, "Matrix", Cancel);
        await client.CreateBucketAsync(admin, project, new { name = "photos" });
        await client.CreateFunctionAsync(admin, project);
        await client.MigrateAsync(admin, project, CreateTable("notes"));
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/email/templates", admin, project,
            new { key = "welcome", name = "Welcome", subject = "Welcome", text = "Hi {{email}}" }), Cancel), HttpStatusCode.Created, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, "/v1/email/project_smtp", admin, project,
            new { host = "127.0.0.1", port = 2525, security = "starttls", username = "agent", password = SmtpPassword, from_address = "app@example.com" }), Cancel),
            HttpStatusCode.OK, Cancel);

        var (_, reader) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.DatabaseRead], name: "Failing");
        using var failed = await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/db/default/tables/missing/rows", reader), Cancel);
        Assert.Equal(HttpStatusCode.NotFound, failed.StatusCode);
        var requestId = failed.Headers.GetValues("Orvano-Request-Id").Single();
        await host.FlushLogsAsync();
        return (project, requestId);
    }
}
