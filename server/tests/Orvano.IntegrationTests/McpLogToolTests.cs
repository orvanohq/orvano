// Tool arguments are written inline so each call reads as the agent sends it.
#pragma warning disable CA1861

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Contracts;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The log tools of spec 0067: the <c>logs.read</c> scope, <c>get_logs</c> and <c>explain_error</c> (<c>log.explain</c>).</summary>
public sealed partial class McpLogToolTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [GeneratedRegex("req_[0-9a-hjkmnp-tv-z]{26}")]
    private static partial Regex RequestIdPattern();

    // covers: AC-1, AC-2, AC-3
    [Fact]
    public async Task An_agent_with_logs_read_explains_its_own_failed_call_and_reads_the_logs()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Logs", Cancel);
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "logs.read"]);

        await using var mcp = await host.McpAsync(token, Cancel);
        var tools = (await mcp.ListToolsAsync(cancellationToken: Cancel)).Select(t => t.Name).ToList();
        Assert.Contains("get_logs", tools);
        Assert.Contains("explain_error", tools);
        Assert.Contains("explain_error", mcp.ServerInstructions ?? "", StringComparison.Ordinal);
        var overview = await mcp.CallToolAsync("get_project_overview", cancellationToken: Cancel);
        Assert.Contains("When a call fails, call explain_error with its request ID.", overview.Structured().GetProperty("next_steps").EnumerateArray().Select(s => s.GetString()));

        // The agent's call fails; its result names the inner request.
        var failed = await mcp.CallToolAsync("query_rows", new Dictionary<string, object?> { ["database"] = "default", ["table"] = "missing" }, cancellationToken: Cancel);
        Assert.True(failed.IsError);
        var requestId = RequestIdPattern().Match(failed.Text()).Value;
        Assert.NotEmpty(requestId);

        // A function line of the same request (as a function call writes it) joins the explanation.
        var projectId = ProjectId.Parse(project, CultureInfo.InvariantCulture);
        var log = host.Services.GetRequiredService<ITenantLog>();
        var function = FunctionId.New();
        log.Write(TenantLogEntry.FunctionLine(projectId, function, RunId.New(), RequestId.Parse(requestId, null), null, null, DateTimeOffset.UtcNow, "stderr",
            TenantLogLevel.Error, "boom", null));
        await host.FlushLogsAsync();

        var explained = await mcp.CallToolAsync("explain_error", new Dictionary<string, object?> { ["request_id"] = requestId }, cancellationToken: Cancel);
        Assert.False(explained.IsError, explained.Text());
        var body = explained.Structured();
        Assert.Equal(requestId, body.Text("request_id"));
        var request = body.GetProperty("request");
        Assert.Equal("db.table_not_found", request.Text("error_code"));
        Assert.Equal(404, request.GetProperty("status").GetInt32());
        Assert.Equal("agent", request.Text("actor_type"));
        var error = body.GetProperty("error");
        Assert.Equal("db.table_not_found", error.Text("code"));
        Assert.False(string.IsNullOrWhiteSpace(error.Text("hint")));
        Assert.StartsWith("https://", error.Text("docs_url"), StringComparison.Ordinal);
        Assert.Contains("answered 404 db.table_not_found: " + error.Text("title"), body.Text("summary"), StringComparison.Ordinal);
        var line = Assert.Single(body.GetProperty("functions").EnumerateArray());
        Assert.Equal("boom", line.Text("message"));
        Assert.Equal(function.ToString(), line.Text("function_id"));
        Assert.False(body.GetProperty("functions_truncated").GetBoolean());

        // get_logs finds the same request; neither read wrote an entry of its own.
        var logs = await mcp.CallToolAsync("get_logs", new Dictionary<string, object?> { ["request_id"] = requestId, ["order"] = "asc" }, cancellationToken: Cancel);
        Assert.False(logs.IsError, logs.Text());
        Assert.Equal(2, logs.Structured().GetProperty("data").GetArrayLength());
        await host.FlushLogsAsync();
        var operations = (await client.SearchLogsAsync(admin, project, "service=api&limit=200")).Select(e => e.Text("operation")).ToList();
        Assert.DoesNotContain("log.explain", operations);
        Assert.DoesNotContain("log.list", operations);

        // A request ID with no entry, or another project's, is not found; a malformed one is refused.
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        var foreign = RequestId.New();
        log.Write(TenantLogEntry.Request(ProjectId.Parse(other, CultureInfo.InvariantCulture), DateTimeOffset.UtcNow, foreign, "GET", "/v1/x", "x.get", 500, 1,
            "internal.error", null, null));
        await host.FlushLogsAsync();
        var missing = await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/logs/requests/{foreign}", token), Cancel);
        await ProblemAsync(missing, HttpStatusCode.NotFound, "logs.request_not_found");
        await ProblemAsync(await client.SendAsync(ContractCheck.Skip(AsAgent(HttpMethod.Get, "/v1/logs/requests/nope", token)), Cancel), HttpStatusCode.BadRequest,
            "id.invalid");
        await ProblemAsync(await client.SendAsync(ContractCheck.Skip(AsAgent(HttpMethod.Get, $"/v1/logs/requests/{FunctionId.New()}", token)), Cancel),
            HttpStatusCode.BadRequest, "id.wrong_type");

        // A person reads the same explanation from the console.
        var person = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/logs/requests/{requestId}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("db.table_not_found", person.GetProperty("error").Text("code"));
    }

    // covers: AC-1, AC-2, AC-3
    [Fact]
    public async Task Without_logs_read_both_log_tools_are_hidden_and_refused_and_a_viewer_issuer_reads()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Logs", Cancel);
        var (_, narrow) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read"]);
        await using (var mcp = await host.McpAsync(narrow, Cancel))
        {
            var tools = (await mcp.ListToolsAsync(cancellationToken: Cancel)).Select(t => t.Name).ToList();
            Assert.DoesNotContain("get_logs", tools);
            Assert.DoesNotContain("explain_error", tools);
            var overview = await mcp.CallToolAsync("get_project_overview", cancellationToken: Cancel);
            Assert.DoesNotContain("When a call fails, call explain_error with its request ID.", overview.Structured().GetProperty("next_steps").EnumerateArray().Select(s => s.GetString()));
            var refused = await mcp.CallToolAsync("get_logs", cancellationToken: Cancel);
            Assert.True(refused.IsError);
        }

        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/logs", narrow), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/logs/requests/{RequestId.New()}", narrow), Cancel), HttpStatusCode.Forbidden,
            "auth.scope_required");

        // A token whose issuer is now a viewer still reads: a log read needs only the viewer role.
        var (member, developer) = await host.JoinAsync(admin, "developer", Cancel);
        var (_, reader) = await client.IssueAgentTokenAsync(developer, project, Cancel, scopes: ["logs.read"]);
        await JsonAsync(await client.SendAsync(Request(HttpMethod.Patch, $"/v1/members/{member}", admin, new { role = "viewer" }), Cancel), HttpStatusCode.OK, Cancel);
        var page = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/logs", reader), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(JsonValueKind.Array, page.GetProperty("data").ValueKind);
    }
}
