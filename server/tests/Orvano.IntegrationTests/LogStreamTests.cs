using System.Net;
using static Orvano.IntegrationTests.CallTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The tenant log stream end to end (spec 0065): capture, buffer, writer and search.</summary>
public sealed class LogStreamTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_guest_call_on_fn_is_found_by_its_request_id_with_the_function_lines_and_the_run_end() // covers: AC-1, AC-2, AC-4, AC-6
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo(201) };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Logs", Cancel);
        var functionId = await client.DeployedAsync(host, admin, project, ["any"]);

        using var response = await client.SendAsync(Call(HttpMethod.Post, project, "hello/orders/42?secret=abc", body: "body text"), Cancel);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var requestId = response.Headers.GetValues("Orvano-Request-Id").Single();
        var key = executor.LastHeaders()["Orvano-Key"];
        await host.FlushLogsAsync();

        var entries = await client.SearchLogsAsync(admin, project, $"request_id={requestId}&order=asc");
        var api = Assert.Single(entries, e => e.Text("service") == "api");
        Assert.Equal("POST", api.Text("method"));
        Assert.Equal("/fn/{project}/{function}/{**path}", api.Text("route"));
        Assert.Null(api.Text("operation"));
        Assert.Equal(201, api.GetProperty("status").GetInt32());
        Assert.Equal("info", api.Text("level"));
        Assert.Equal("anonymous", api.Text("actor_type"));
        Assert.Null(api.Text("actor_id"));
        Assert.StartsWith("POST /fn/{project}/{function}/{**path} 201 in ", api.Text("message"), StringComparison.Ordinal);

        var lines = entries.Where(e => e.Text("service") == "functions" && e.Text("stream") is not null).ToList();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, l => Assert.Equal(functionId, l.Text("function_id")));
        var plain = Assert.Single(lines, l => l.Text("stream") == "stdout");
        Assert.DoesNotContain(key, plain.Text("message")!, StringComparison.Ordinal);
        Assert.Contains("[redacted]", plain.Text("message")!, StringComparison.Ordinal);
        var structured = Assert.Single(lines, l => l.Text("stream") == "stderr");
        Assert.Equal("warn", structured.Text("level"));
        Assert.Equal("structured", structured.Text("message"));
        Assert.Equal("u1", structured.GetProperty("fields").GetProperty("user").GetString());

        var end = Assert.Single(entries, e => e.Text("outcome") is not null);
        Assert.Equal("ok", end.Text("outcome"));
        Assert.Equal(201, end.GetProperty("status").GetInt32());
        Assert.StartsWith("run run_", end.Text("message"), StringComparison.Ordinal);

        // Nothing of the path as sent, the query or the body reaches the stream.
        var all = string.Join("\n", (await client.SearchLogsAsync(admin, project)).Select(e => e.GetRawText()));
        Assert.DoesNotContain("orders/42", all, StringComparison.Ordinal);
        Assert.DoesNotContain("secret=abc", all, StringComparison.Ordinal);
        Assert.DoesNotContain("body text", all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_management_request_is_logged_with_its_operation_and_caller_and_the_search_itself_is_not() // covers: AC-1, AC-5
    {
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Logs", Cancel);
        using (var missing = await client.SendAsync(Fn(HttpMethod.Get, "/nope", admin, project), Cancel))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        await client.SearchLogsAsync(admin, project);
        await host.FlushLogsAsync();

        var entries = await client.SearchLogsAsync(admin, project);
        var entry = Assert.Single(entries);
        Assert.Equal("function.get", entry.Text("operation"));
        Assert.Equal("/v1/functions/{function}", entry.Text("route"));
        Assert.Equal(404, entry.GetProperty("status").GetInt32());
        Assert.Equal("warn", entry.Text("level"));
        Assert.Equal("function.not_found", entry.Text("error_code"));
        Assert.Equal("account", entry.Text("actor_type"));
        Assert.StartsWith("acc_", entry.Text("actor_id"), StringComparison.Ordinal);
    }
}
