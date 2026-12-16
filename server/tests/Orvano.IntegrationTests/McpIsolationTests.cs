// Tool arguments are written inline so each call reads as the agent sends it.
#pragma warning disable CA1861

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Database;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>A tool call is its own request (spec 0035, AC-7, AC-10a and AC-15): headers, limits, traces, metrics, logs and connections.</summary>
public sealed class McpIsolationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Task<long> BusyConnectionsAsync(OrvanoAppFactory host, string owner)
    {
        var app = host.Services.GetRequiredService<DatabaseLogins>().AppUser;
        return ScalarAsync<long>(owner, "SELECT count(*) FROM pg_stat_activity WHERE usename = $1 AND state <> 'idle'", Cancel, app);
    }

    private static async Task<int> RemainingAsync(HttpClient client, string token)
    {
        using var response = await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", token), Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return int.Parse(response.Headers.GetValues("RateLimit-Remaining").Single(), System.Globalization.CultureInfo.InvariantCulture);
    }

    // covers: AC-7, AC-15
    [Fact]
    public async Task A_tool_call_runs_as_the_agent_alone_counts_in_its_limit_and_leaves_a_trace_metrics_and_logs_without_values()
    {
        var calls = new ConcurrentQueue<string>();
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Orvano.Ai" && instrument.Name.StartsWith("orvano.ai.mcp.", StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            calls.Enqueue($"{instrument.Name} {string.Join(" ", tags.ToArray().Select(t => $"{t.Key}={t.Value}"))}"));
        meters.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
            calls.Enqueue($"{instrument.Name} {string.Join(" ", tags.ToArray().Select(t => $"{t.Key}={t.Value}"))}"));
        meters.Start();
        var activities = new ConcurrentQueue<Activity>();
        using var tracer = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(tracer);

        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Api:RateLimits:Server"] = "100" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("notes"), AddColumn("notes", "body", "text"));
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write", "admin"]);

        // An outer session cookie is not forwarded: the inner caller is the agent.
        await using var mcp = await host.McpAsync(token, Cancel, new Dictionary<string, string> { ["Cookie"] = $"{CookieName}={admin.Cookie}" });
        var overview = await mcp.CallToolAsync("get_project_overview", cancellationToken: Cancel);
        Assert.Equal("agent", overview.Structured().GetProperty("caller").GetProperty("type").GetString());

        // A tool call counts twice in the token's own limit: its token check and the call. The direct read counts once.
        var before = await RemainingAsync(client, token);
        await mcp.CallToolAsync("describe_schema", new Dictionary<string, object?> { ["database"] = "default" }, cancellationToken: Cancel);
        Assert.Equal(before - 3, await RemainingAsync(client, token));

        var plan = await mcp.CallToolAsync("plan_migration", new Dictionary<string, object?>
        {
            ["database"] = "default",
            ["operations"] = new[] { new { type = "add_column", table = "notes", column = "secret_marker_column", column_type = "text" } },
        }, cancellationToken: Cancel);
        await mcp.CallToolAsync("apply_migration", new Dictionary<string, object?> { ["database"] = "default", ["migration_id"] = plan.Structured().GetProperty("id").GetString() }, cancellationToken: Cancel);
        var refused = await mcp.CallToolAsync("query_rows", new Dictionary<string, object?> { ["database"] = "default", ["table"] = "ghosts", ["filter"] = "body.eq.secret_filter_value" },
            cancellationToken: Cancel);
        Assert.True(refused.IsError);
        await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(() => mcp.CallToolAsync("nope_tool", cancellationToken: Cancel).AsTask());

        Assert.Contains("orvano.ai.mcp.tool_calls tool=get_project_overview outcome=ok", calls);
        Assert.Contains("orvano.ai.mcp.tool_calls tool=query_rows outcome=refused", calls);
        Assert.Contains("orvano.ai.mcp.tool_calls tool=unknown outcome=error", calls);
        Assert.Contains("orvano.ai.mcp.tool_duration tool=apply_migration", calls);
        Assert.DoesNotContain(calls, c => c.Contains("nope_tool", StringComparison.Ordinal));

        var toolSpans = activities.Where(a => a.OperationName == "orvano.mcp.tool_call").ToList();
        // The listener hears every host in the process, so other tests' apply spans may be here too: one of them is ours.
        var applySpans = toolSpans.Where(a => (string?)a.GetTagItem("orvano.mcp.tool") == "apply_migration").ToList();
        Assert.Contains(applySpans, span => span.ParentSpanId != default && activities.Any(a => a.SpanId == span.ParentSpanId));

        var lines = host.Logs.Entries.Where(e => e.Category.Contains("McpToolRunner", StringComparison.Ordinal)).Select(e => e.Message).ToList();
        Assert.Contains(lines, l => l.StartsWith("MCP tool query_rows answered refused (status 404, code db.table_not_found, inner request req_", StringComparison.Ordinal));
        Assert.Contains(host.Logs.Entries, e => e.Category.Contains("MigrationApplier", StringComparison.Ordinal) && e.Scope is { } scope
            && scope.TryGetValue("mcp_tool", out var tool) && (string?)tool == "apply_migration");
        Assert.DoesNotContain(token, host.Logs.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("secret_filter_value", host.Logs.AllText, StringComparison.Ordinal);
        Assert.Equal(0, await BusyConnectionsAsync(host, owner));
    }

    // covers: AC-10a
    [Fact]
    public async Task A_call_past_the_tool_timeout_answers_request_timeout_and_gives_its_connection_back()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Ai:Mcp:ToolTimeout"] = "00:00:30",
            ["Database:Tenant:LockTimeout"] = "00:02:00",
            ["Database:Tenant:BypassStatementTimeout"] = "00:02:00",
        });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.MigrateAsync(admin, project, CreateTable("notes"), AddColumn("notes", "body", "text"));
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "admin"]);
        await using var mcp = await host.McpAsync(token, Cancel);

        // Hold the table so the read waits past the tool timeout.
        await using var holder = new NpgsqlConnection(postgres.SuperuserFor(owner));
        await holder.OpenAsync(Cancel);
        await using var transaction = await holder.BeginTransactionAsync(Cancel);
        await using (var command = new NpgsqlCommand($"LOCK TABLE \"{project}\".notes IN ACCESS EXCLUSIVE MODE", holder, transaction))
        {
            await command.ExecuteNonQueryAsync(Cancel);
        }

        var started = Stopwatch.StartNew();
        var result = await mcp.CallToolAsync("query_rows", new Dictionary<string, object?> { ["database"] = "default", ["table"] = "notes" }, cancellationToken: Cancel);
        Assert.True(result.IsError, result.Text());
        Assert.Equal("request.timeout", result.Structured().GetProperty("code").GetString());
        Assert.InRange(started.Elapsed, TimeSpan.FromSeconds(29), TimeSpan.FromSeconds(90));
        await transaction.RollbackAsync(Cancel);

        var ok = await mcp.CallToolAsync("query_rows", new Dictionary<string, object?> { ["database"] = "default", ["table"] = "notes" }, cancellationToken: Cancel);
        Assert.False(ok.IsError, ok.Text());
        Assert.Equal(0, await BusyConnectionsAsync(host, owner));
    }
}
