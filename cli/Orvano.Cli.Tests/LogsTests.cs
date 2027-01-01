using Orvano.Cli.Commands.Logs;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano logs</c> and <c>--follow</c> (spec 0070, AC-20, AC-21).</summary>
public sealed class LogsTests : IDisposable
{
    private readonly TestCli _cli = new();

    public LogsTests()
    {
        _cli.SignIn();
        _cli.Link();
    }

    public void Dispose() => _cli.Dispose();

    private static string Entry(string id, string at, string message = "GET /v1/db/rows", string extra = "") => $$"""
        {"id":"{{id}}","at":"{{at}}","service":"api","level":"info","message":"{{message}}","request_id":"req_{{id}}","fields":{}{{extra}}}
        """;

    private static string Page(string? next, params string[] entries) =>
        $$"""{"data":[{{string.Join(",", entries)}}],"next_cursor":{{(next is null ? "null" : $"\"{next}\"")}}}""";

    private string Since(TimeSpan before) => Uri.EscapeDataString(LogsCommand.Format(_cli.Time.Now - before));

    // ---- AC-20 --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task One_page_newest_first_is_printed_oldest_first()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/logs?order=desc&limit=100", 200, Page("c1",
            Entry("log_2", "2026-12-08T12:00:02Z", "Called", extra: ""","method":"GET","route":"/v1/db/rows","status":200,"duration_ms":12"""),
            Entry("log_1", "2026-12-08T12:00:01.5Z", "Line\\nbreak")));

        var code = await _cli.RunAsync("logs");
        Assert.True(code == 0, _cli.Error);
        var lines = _cli.Out.TrimEnd().Split('\n');
        Assert.Equal("2026-12-08T12:00:01.500Z INFO api Line break req_log_1", lines[0]);
        Assert.Equal("2026-12-08T12:00:02.000Z INFO api Called GET /v1/db/rows 200 12ms req_log_2", lines[1]);

        Assert.Equal("2026-12-08T12:00:03.000Z INFO api GET /v1/db/rows 200 in 12 ms req_log_3", LogsCommand.Line(System.Text.Json.Nodes.JsonNode.Parse(Entry("log_3", "2026-12-08T12:00:03Z", "GET /v1/db/rows 200 in 12 ms",
            ""","method":"GET","route":"/v1/db/rows","status":200,"duration_ms":12"""))!.AsObject()));

        Assert.Equal(0, await _cli.RunAsync("logs", "--json"));
        Assert.Equal(["log_1", "log_2"], _cli.OutJson["data"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()));
        Assert.True(_cli.OutJson["more"]!.GetValue<bool>());
        Assert.Equal(TestCli.ProjectId, _cli.OutJson["project"]!["id"]!.GetValue<string>());
    }

    // Spec 0031, AC-7: what a function logged may come from anyone, and no output carries terminal escape codes.
    [Fact]
    public async Task A_message_reaches_the_terminal_with_no_control_character()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/logs?order=desc&limit=100", 200, Page(null, Entry("log_1", "2026-12-08T12:00:01Z", "a\\tb \\u001b[2J\\u001b]0;title\\u0007c")));

        Assert.Equal(0, await _cli.RunAsync("logs"));
        Assert.Equal("2026-12-08T12:00:01.000Z INFO api a\tb \\u001B[2J\\u001B]0;title\\u0007c req_log_1", _cli.Out.TrimEnd());

        Assert.Equal(0, await _cli.RunAsync("logs", "--json"));
        Assert.Equal("a\tb \u001b[2J\u001b]0;title\u0007c", _cli.OutJson["data"]![0]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Filters_ages_and_a_function_name_become_the_query()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello", 200, """{"id":"fnc_01jf0000000000000000000000","name":"hello"}""");
        var path = $"/v1/logs?since={Since(TimeSpan.FromMinutes(15))}&until={Uri.EscapeDataString("2026-12-08T12:00:00.000Z")}&service=functions&level=warn"
            + "&request_id=req_1&function=fnc_01jf0000000000000000000000&q=timed%20out&order=desc&limit=20";
        _cli.Api.On(HttpMethod.Get, path, 200, Page(null));

        Assert.Equal(0, await _cli.RunAsync("logs", "--since", "15m", "--until", "2026-12-08T13:00:00+01:00", "--service", "functions", "--level", "warn",
            "--request-id", "req_1", "--function", "hello", "--search", "timed out", "--limit", "20"));
        Assert.Equal("No log entries match.", _cli.Out.Trim());
    }

    [Fact]
    public async Task The_sites_service_is_a_filter()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/logs?service=sites&order=desc&limit=100", 200, Page(null));

        Assert.Equal(0, await _cli.RunAsync("logs", "--service", "sites"));
        Assert.Equal("No log entries match.", _cli.Out.Trim());
    }

    [Theory]
    [InlineData("--since", "yesterday")]
    [InlineData("--since", "2026-12-08T12:00:00")]
    [InlineData("--since", "15w")]
    [InlineData("--since", "900000d")]
    [InlineData("--since", "999999999d")]
    [InlineData("--until", "999999999h")]
    [InlineData("--limit", "0")]
    [InlineData("--limit", "201")]
    [InlineData("--search", "")]
    [InlineData("--level", "trace")]
    public async Task Bad_flags_are_usage_errors(string flag, string value)
    {
        Assert.Equal(2, await _cli.RunAsync("logs", flag, value));
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task A_long_search_and_follow_with_until_are_refused()
    {
        Assert.Equal(2, await _cli.RunAsync("logs", "--search", new string('x', 201)));
        Assert.Equal(2, await _cli.RunAsync("logs", "--follow", "--until", "1h", "--json"));
        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    // ---- AC-21 --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Follow_polls_with_an_overlap_and_prints_each_entry_once()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/logs?order=desc&limit=100", 200, Page(null, Entry("log_2", "2026-12-08T11:59:59Z"), Entry("log_1", "2026-12-08T11:59:58Z")));
        // The first poll overlaps 15 seconds before log_2 and walks two pages; log_2 comes again and is not printed twice.
        _cli.Api.On(HttpMethod.Get, $"/v1/logs?since={Uri.EscapeDataString("2026-12-08T11:59:44.000Z")}&order=asc&limit=200", 200,
            Page("p2", Entry("log_2", "2026-12-08T11:59:59Z"), Entry("log_3", "2026-12-08T12:00:01Z")));
        _cli.Api.On(HttpMethod.Get, $"/v1/logs?since={Uri.EscapeDataString("2026-12-08T11:59:44.000Z")}&order=asc&limit=200&cursor=p2", 200,
            Page(null, Entry("log_4", "2026-12-08T11:59:57Z")));
        // The next poll starts 15 seconds before log_3, the newest printed.
        _cli.Api.On(HttpMethod.Get, $"/v1/logs?since={Uri.EscapeDataString("2026-12-08T11:59:46.000Z")}&order=asc&limit=200", 200,
            Page(null, Entry("log_3", "2026-12-08T12:00:01Z"), Entry("log_5", "2026-12-08T12:00:03Z")));
        _cli.StopAfterWaits = 3;

        Assert.Equal(130, await _cli.RunAsync("logs", "--follow"));
        var ids = _cli.Out.TrimEnd().Split('\n').Select(l => l[(l.LastIndexOf("req_", StringComparison.Ordinal) + 4)..]).ToList();
        Assert.Equal(["log_1", "log_2", "log_3", "log_4", "log_5"], ids);
        Assert.Equal([LogsCommand.PollInterval, LogsCommand.PollInterval, LogsCommand.PollInterval], _cli.Waits);
        Assert.All(_cli.Api.Requests.Skip(1), r => Assert.Contains("order=asc", r.Path, StringComparison.Ordinal));
    }

    // The overlap reads what the first page left out again: an entry before --since, or past --limit, stays out.
    [Theory]
    [InlineData("--since", "2s")]
    [InlineData("--limit", "1")]
    public async Task Follow_never_prints_what_the_first_page_left_out(string flag, string value)
    {
        var first = flag == "--since" ? $"/v1/logs?since={Since(TimeSpan.FromSeconds(2))}&order=desc&limit=100" : "/v1/logs?order=desc&limit=1";
        _cli.Api.On(HttpMethod.Get, first, 200, Page(flag == "--limit" ? "c1" : null, Entry("log_2", "2026-12-08T11:59:59Z")));
        _cli.Api.On(HttpMethod.Get, $"/v1/logs?since={Uri.EscapeDataString("2026-12-08T11:59:44.000Z")}&order=asc&limit=200", 200,
            Page(null, Entry("log_1", "2026-12-08T11:59:50Z"), Entry("log_2", "2026-12-08T11:59:59Z"), Entry("log_3", "2026-12-08T11:59:59.5Z")));
        _cli.StopAfterWaits = 2;

        Assert.Equal(130, await _cli.RunAsync("logs", "--follow", flag, value));

        Assert.DoesNotContain("req_log_1", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("req_log_2", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("req_log_3", _cli.Out, StringComparison.Ordinal);
    }

    // The query's start is cut to milliseconds, so what it remembers must reach as far back.
    [Fact]
    public async Task Follow_prints_an_entry_in_the_millisecond_of_the_start_once()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/logs?order=desc&limit=100", 200,
            Page(null, Entry("log_2", "2026-12-08T11:59:20.123900Z"), Entry("log_1", "2026-12-08T11:59:05.123400Z")));
        _cli.Api.On(HttpMethod.Get, $"/v1/logs?since={Uri.EscapeDataString("2026-12-08T11:59:05.123Z")}&order=asc&limit=200", 200,
            Page(null, Entry("log_1", "2026-12-08T11:59:05.123400Z"), Entry("log_2", "2026-12-08T11:59:20.123900Z")));
        _cli.StopAfterWaits = 4;

        Assert.Equal(130, await _cli.RunAsync("logs", "--follow"));

        Assert.Equal(2, _cli.Out.TrimEnd().Split('\n').Length);
    }

    [Fact]
    public async Task Follow_starts_from_the_server_date_when_nothing_was_printed()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/logs?order=desc&limit=100", _ => Json(200, Page(null), ("Date", "Tue, 08 Dec 2026 10:00:00 GMT")));
        _cli.Api.On(HttpMethod.Get, $"/v1/logs?since={Uri.EscapeDataString("2026-12-08T09:59:45.000Z")}&order=asc&limit=200", 200, Page(null));
        _cli.StopAfterWaits = 2;

        Assert.Equal(130, await _cli.RunAsync("logs", "--follow"));
        Assert.Equal(2, _cli.Api.Requests.Count);
    }

    [Fact]
    public async Task Follow_backs_off_when_busy_and_carries_on()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/logs?order=desc&limit=100", 200, Page(null, Entry("log_1", "2026-12-08T11:59:58Z")));
        _cli.Api.On(HttpMethod.Get, $"/v1/logs?since={Uri.EscapeDataString("2026-12-08T11:59:43.000Z")}&order=asc&limit=200",
            _ => Problem(503, "logs.busy"),
            _ => Problem(429, "platform.rate_limited", retryAfter: 7),
            Refused,
            _ => Json(200, Page(null, Entry("log_2", "2026-12-08T12:00:00Z"))));
        _cli.StopAfterWaits = 8;

        Assert.Equal(130, await _cli.RunAsync("logs", "--follow"));
        var two = TimeSpan.FromSeconds(2);
        Assert.Equal([two, two, two, TimeSpan.FromSeconds(7), two, TimeSpan.FromSeconds(8), two, two], _cli.Waits);
        Assert.Contains("Logs are busy, trying again in 2s.", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Logs are busy, trying again in 7s.", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("req_log_2", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Follow_stops_on_any_other_error()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/logs?order=desc&limit=100", 200, Page(null, Entry("log_1", "2026-12-08T11:59:58Z")));
        _cli.Api.On(HttpMethod.Get, $"/v1/logs?since={Uri.EscapeDataString("2026-12-08T11:59:43.000Z")}&order=asc&limit=200", _ => Problem(403, "auth.scope_required"));

        Assert.Equal(4, await _cli.RunAsync("logs", "--follow"));
    }

    [Fact]
    public async Task Follow_json_writes_json_lines()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/logs?order=desc&limit=100", 200, Page(null, Entry("log_2", "2026-12-08T11:59:59Z"), Entry("log_1", "2026-12-08T11:59:58Z")));
        _cli.Api.On(HttpMethod.Get, $"/v1/logs?since={Uri.EscapeDataString("2026-12-08T11:59:44.000Z")}&order=asc&limit=200", _ => Problem(503, "logs.busy"));
        _cli.StopAfterWaits = 2;

        Assert.Equal(130, await _cli.RunAsync("logs", "--follow", "--json"));
        var lines = _cli.Out.TrimEnd().Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.Equal("log_1", System.Text.Json.Nodes.JsonNode.Parse(lines[0])!["id"]!.GetValue<string>());
        Assert.DoesNotContain("busy", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void The_follower_forgets_ids_older_than_the_overlap()
    {
        using var output = new StringWriter();
        using var cli = new TestCli();
        var host = cli.Host(output, output);
        var start = DateTimeOffset.Parse("2026-12-08T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var follower = new LogFollower(new Core.CliContext(host, Cli.Build(host).Parse("logs")), start);
        follower.Print([.. Enumerable.Range(0, 100).Select(i => System.Text.Json.Nodes.JsonNode.Parse(Entry($"log_{i}", LogsCommand.Format(start.AddSeconds(i))))!.AsObject())]);
        Assert.InRange(follower.Remembered, 15, 16);
        Assert.Equal(100, output.ToString().TrimEnd().Split('\n').Length);
    }
}
