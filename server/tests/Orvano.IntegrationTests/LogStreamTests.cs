using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.CallTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The tenant log stream end to end (spec 0065): capture, buffer, writer and search.</summary>
public sealed class LogStreamTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly string[] UserCreated = ["user.created"];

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

        // The fake executor reports a 21 ms run, longer than the call really takes here, so the run end entry
        // (started_at + duration_ms) can be a few milliseconds in the future; search past it instead of the default now.
        var until = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(1).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        var entries = await client.SearchLogsAsync(admin, project, $"request_id={requestId}&until={until}&order=asc");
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
    public async Task A_realtime_socket_writes_one_entry_when_it_ends_however_long_it_was_open() // covers: AC-1
    {
        var clock = new ManualClock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var (host, _, admin) = await PermissionTestSupport.StartWithRowsAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sockets", Cancel);
        await host.StartRealtimeAsync();

        // One of five minutes, whose entry stands at its start, and one of two days, which began before the oldest day
        // the stream takes, so its entry stands at its end.
        foreach (var (open, at) in new[]
        {
            (TimeSpan.FromMinutes(5), clock.GetUtcNow()),
            (TimeSpan.FromHours(49), clock.GetUtcNow().AddMinutes(5).AddHours(49)),
        })
        {
            var (socket, _) = await host.SignedInAsync(project, null);
            await host.FlushLogsAsync();
            var before = await client.SearchLogsAsync(admin, project);
            Assert.Equal(open < TimeSpan.FromHours(1) ? 0 : 1, before.Count(e => e.Text("operation") == "realtime.connect"));
            clock.Advance(open);
            await socket.DisposeAsync();

            System.Text.Json.JsonElement entry = default;
            var until = DateTime.UtcNow.AddSeconds(20);
            while (entry.ValueKind == System.Text.Json.JsonValueKind.Undefined)
            {
                Assert.True(DateTime.UtcNow < until, $"No entry for the socket that was open for {open}.");
                await Task.Delay(500, Cancel);
                await host.FlushLogsAsync();
                entry = (await client.SearchLogsAsync(admin, project, $"since={Stamp(at.AddMinutes(-1))}&until={Stamp(at.AddMinutes(1))}"))
                    .SingleOrDefault(e => e.Text("operation") == "realtime.connect");
            }

            Assert.True(Near(entry, at), entry.GetRawText());
            Assert.Equal("api", entry.Text("service"));
            Assert.Equal("GET", entry.Text("method"));
            Assert.Equal("/v1/realtime", entry.Text("route"));
            Assert.Equal("info", entry.Text("level"));
            Assert.Null(entry.Text("actor_type"));
        }
    }

    private static string Stamp(DateTimeOffset at) => Uri.EscapeDataString(at.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));

    private static bool Near(System.Text.Json.JsonElement entry, DateTimeOffset at) => (entry.GetProperty("at").GetDateTimeOffset() - at).Duration() < TimeSpan.FromSeconds(1);

    [Fact]
    public async Task Triggered_runs_reach_the_stream_as_system_and_a_refused_try_writes_its_run_end() // covers: AC-2
    {
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor { InvokeBehavior = Echo() });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Logs", Cancel);
        var hello = await client.DeployedAsync(host, admin, project, ["any"]);
        var idle = (await client.CreateFunctionAsync(admin, project, "idle")).GetProperty("id").GetString()!;
        await host.ArmTriggersAsync();
        await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated });
        await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated }, "idle");
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.AuthWrite]);
        using (var created = await client.SendAsync(WithKey(HttpMethod.Post, "/v1/users", key, project, new { email = "fires@example.com" }), Cancel))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        await host.FireTriggersAsync();
        await host.FlushLogsAsync();

        var until = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(1).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        var ends = (await client.SearchLogsAsync(admin, project, $"service=functions&until={until}")).Where(e => e.Text("outcome") is not null).ToList();
        Assert.All(ends, e =>
        {
            Assert.Equal("system", e.Text("actor_type"));
            Assert.Null(e.Text("actor_id"));
        });

        var ran = Assert.Single(ends, e => e.Text("function_id") == hello);
        Assert.Equal("ok", ran.Text("outcome"));
        var refused = Assert.Single(ends, e => e.Text("function_id") == idle);
        Assert.Equal("not_deployed", refused.Text("outcome"));
        Assert.Equal("error", refused.Text("level"));
        Assert.Matches("^run run_[0-9a-z]+ not_deployed after 0 ms$", refused.Text("message")!);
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

    [Fact]
    public async Task A_failed_request_logs_only_typed_fields_never_its_exception_query_header_or_body() // covers: AC-3
    {
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Leaks", Cancel);
        var (_, secret) = await client.CreateKeyAsync(admin, project, Cancel);

        using var request = WithKey(HttpMethod.Post, "/v1/test/keys/throw?token=PLANTED_QUERY&mode=print", secret, project);
        request.Headers.TryAddWithoutValidation("X-Planted", "PLANTED_HEADER");
        request.Headers.TryAddWithoutValidation("Cookie", "orvano=PLANTED_COOKIE");
        request.Content = new StringContent("{\"password\":\"PLANTED_BODY\"}", Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        using (var response = await client.SendAsync(ContractCheck.Skip(request), Cancel))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        }

        await host.FlushLogsAsync();
        var entries = await client.SearchLogsAsync(admin, project);
        var entry = Assert.Single(entries, e => e.Text("level") == "error");
        Assert.Equal("/v1/test/keys/throw", entry.Text("route"));
        Assert.Equal(500, entry.GetProperty("status").GetInt32());
        Assert.Equal("error", entry.Text("level"));
        Assert.Equal("internal.error", entry.Text("error_code"));
        Assert.Equal("api_key", entry.Text("actor_type"));

        // The key create's own entry is in the scan too: its answer held the secret.
        var text = string.Join('\n', entries.Select(e => e.GetRawText()));
        foreach (var planted in new[] { "PLANTED", "hunter2", "select ", "InvalidOperationException", " at ", "token=", "mode=print", secret, "ork_" })
        {
            Assert.DoesNotContain(planted, text, StringComparison.Ordinal);
        }
    }
}
