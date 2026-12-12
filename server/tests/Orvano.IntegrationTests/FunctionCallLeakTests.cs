using System.Net;
using System.Text;
using Orvano.Modules.Functions.Executor;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CallTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0062, AC-19: no body, header value, query, path, log line, key, token or secret value reaches a log or a platform row.</summary>
public sealed class FunctionCallLeakTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Body = "planted-body-7c1e";
    private const string HeaderValue = "planted-header-93ab";
    private const string Secret = "planted-secret-value-55d0";
    private const string LogLine = "planted-log-line-0f2a";
    private const string PathPart = "planted-path-1b77";
    private const string QueryPart = "planted-query-c4e9";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Nothing_planted_reaches_a_log_an_event_an_audit_row_a_job_or_a_stored_idempotency_answer() // covers: AC-19, AC-11
    {
        var executor = new FakeExecutor();
        var keys = new List<string>();
        var problem = false;
        executor.InvokeBehavior = request =>
        {
            keys.Add(request.Request.Headers!["Orvano-Key"]);
            if (problem)
            {
                var quoted = $"{Body} {HeaderValue} {Secret} {request.Request.Path} {request.Request.Query}";
                throw new ExecutorProblemException(new Problem("https://orvano.dev/errors/sandbox.internal", "x", 500, "sandbox.internal", quoted, quoted, "", RequestId.New(), null));
            }

            return Task.FromResult(new SandboxInvocationResult(SandboxOutcome.Ok, 200, new Dictionary<string, string> { ["X-Back"] = HeaderValue },
                Convert.ToBase64String(Encoding.UTF8.GetBytes(Body)), 4, false, "sbx_fake",
                [new SandboxLogLine(DateTimeOffset.UtcNow, "stdout", $"{LogLine} {Secret} {request.Request.Headers["Orvano-Key"]}")], 0, true));
        };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string>
        {
            ["Logging:LogLevel:Default"] = "Debug",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel, "Leaks");
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/secrets", admin, project, new { name = "PLANTED", value = Secret }), Cancel),
            HttpStatusCode.OK, Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["functions.write", "functions.read"]);

        async Task CallAllAsync()
        {
            using var fn = Call(HttpMethod.Post, project, $"hello/{PathPart}?q={QueryPart}", user.AccessToken, Body);
            fn.Headers.TryAddWithoutValidation("X-Planted", HeaderValue);
            (await client.SendAsync(fn, Cancel)).Dispose();

            using var invoke = Anonymous(HttpMethod.Post, "/v1/functions/hello/invoke", project,
                new { path = "/" + PathPart, query = "q=" + QueryPart, headers = new Dictionary<string, string> { ["X-Planted"] = HeaderValue }, body = Body });
            invoke.Headers.TryAddWithoutValidation("Idempotency-Key", "leak-" + Guid.NewGuid());
            (await client.SendAsync(invoke, Cancel)).Dispose();

            await using var mcp = await host.McpAsync(agent, Cancel);
            await mcp.CallToolAsync("invoke_function", new Dictionary<string, object?>
            {
                ["function"] = "hello",
                ["path"] = "/" + PathPart,
                ["query"] = "q=" + QueryPart,
                ["headers"] = new Dictionary<string, string> { ["X-Planted"] = HeaderValue },
                ["body"] = Body,
            }, cancellationToken: Cancel);
        }

        await CallAllAsync();
        problem = true;
        await CallAllAsync();
        Assert.Equal(6, keys.Count);

        var rows = new StringBuilder();
        foreach (var (table, filter) in new[]
                 {
                     ("core.outbox_events", "true"), ("core.events", "true"), ("core.audit_events", "true"), ("core.jobs", "true"), ("core.idempotency_keys", "true"),
                 })
        {
            rows.AppendLine(await ScalarAsync<string>(owner, $"SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM {table} t WHERE {filter}", Cancel));
        }

        var runs = await ScalarAsync<string>(owner, "SELECT coalesce(string_agg(r::text, E'\\n'), '') FROM functions.runs r", Cancel);
        Assert.Contains(LogLine, runs, StringComparison.Ordinal);
        Assert.Equal(6, (await RunsAsync(owner, project)).Count);

        var logs = host.Logs.AllText;
        Assert.Contains("Call of function", logs, StringComparison.Ordinal);
        foreach (var (where, text) in new Dictionary<string, string> { ["logs"] = logs, ["rows"] = rows.ToString() })
        {
            foreach (var planted in new[] { Body, HeaderValue, Secret, LogLine, PathPart, QueryPart, user.AccessToken }.Concat(keys))
            {
                Assert.False(text.Contains(planted, StringComparison.Ordinal), $"The {where} hold {planted[..Math.Min(planted.Length, 16)]}.");
            }
        }

        foreach (var planted in new[] { Secret, PathPart, QueryPart, user.AccessToken }.Concat(keys))
        {
            Assert.False(runs!.Contains(planted, StringComparison.Ordinal), $"The runs hold {planted[..Math.Min(planted.Length, 16)]}.");
        }
    }
}
