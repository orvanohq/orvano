using System.Text.Json.Nodes;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano functions invoke</c> and <c>orvano functions runs list|get</c> (spec 0062).</summary>
public sealed class InvokeTests : IDisposable
{
    private const string AgentToken = "ora_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef";
    private const string RunId = "run_01jf0000000000000000000000";

    private static readonly string Current = $$"""
        {"id":"agt_01jf0000000000000000000000","project":{"id":"{{TestCli.ProjectId}}","name":"blog"},"name":"Claude Code","scopes":["functions.write"],
         "dry_run_only":false,"secret_hint":"cdef","status":"live","issued_by":{"id":"acc_01jf0000000000000000000000","name":"Ada"},
         "expires_at":"2026-12-08T20:00:00Z","revoked_at":null,"revoked_reason":null,"last_used_at":null,"created_at":"2026-12-08T12:00:00Z","updated_at":"2026-12-08T12:00:00Z"}
        """;

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    private static string Result(string body, string encoding = "utf8") =>
        $$"""{"run_id":"{{RunId}}","status":201,"headers":{"content-type":"text/plain"},"body":"{{body}}","body_encoding":"{{encoding}}","duration_ms":12,"cold_start":true}""";

    private const string Run = $$"""{"id":"{{RunId}}","function_id":"fnc_01jf0000000000000000000000","deployment_id":"dpl_01jf0000000000000000000000","parent_run_id":null,"trigger":"call","caller_type":"account","caller_id":"acc_01jf0000000000000000000000","method":"POST","depth":1,"request_id":"req_01jf0000000000000000000000","outcome":"ok","status":201,"duration_ms":12,"cold_start":true,"started_at":"2026-12-10T12:00:00Z"}""";

    [Fact]
    public async Task Invoke_with_a_cli_login_calls_the_twin_once_with_the_request_and_prints_the_answer()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/functions/hello/test_invoke", 200, Result("made it"));

        Assert.Equal(0, await _cli.RunAsync("functions", "invoke", "hello", "-X", "put", "--path", "/a/b", "--query", "x=1", "-H", "X-One: 1", "-H", "X-One: 2",
            "-d", "hi"));

        var sent = Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/functions/hello/test_invoke"));
        Assert.Equal("""{"method":"PUT","path":"/a/b","query":"x=1","headers":{"X-One":"1, 2"},"body":"hi","body_encoding":"utf8"}""", sent.Body);
        Assert.Null(sent.Header("Idempotency-Key"));
        Assert.Equal(TestCli.ProjectId, sent.Header("Orvano-Project"));
        Assert.Contains($"hello answered 201 in 12 ms (cold start). Run {RunId}.", _cli.Error, StringComparison.Ordinal);
        Assert.Equal("made it", _cli.Out);

        // In a terminal the next prompt starts on its own line; a pipe or a file gets the body as it is.
        _cli.OutputTerminal = true;
        Assert.Equal(0, await _cli.RunAsync("functions", "invoke", "hello"));
        Assert.Equal("made it\n", _cli.Out.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Invoke_is_never_retried_since_a_retry_would_run_the_function_again()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/functions/hello/test_invoke", _ => Problem(503, "function_call.unavailable"));

        Assert.Equal(9, await _cli.RunAsync("functions", "invoke", "hello", "--json"));

        Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/functions/hello/test_invoke"));
        Assert.Equal("function_call.unavailable", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Invoke_sends_a_file_as_base64_and_writes_a_binary_answer_to_output()
    {
        _cli.SignIn();
        _cli.Link();
        File.WriteAllBytes(Path.Combine(_cli.Work, "in.bin"), [0, 1, 255]);
        _cli.Api.On(HttpMethod.Post, "/v1/functions/hello/test_invoke", 200, Result(Convert.ToBase64String([9, 8, 7]), "base64"));

        Assert.Equal(0, await _cli.RunAsync("functions", "invoke", "hello", "--data-file", "in.bin", "-o", "out.bin"));

        var body = JsonNode.Parse(_cli.Api.To(HttpMethod.Post, "/v1/functions/hello/test_invoke")[0].Body!)!;
        Assert.Equal(("AAH/", "base64"), (body["body"]!.GetValue<string>(), body["body_encoding"]!.GetValue<string>()));
        Assert.Equal([9, 8, 7], File.ReadAllBytes(Path.Combine(_cli.Work, "out.bin")));
        Assert.Contains("Wrote the body to out.bin.", _cli.Error, StringComparison.Ordinal);
        Assert.Equal("", _cli.Out);
        Assert.Equal(2, await _cli.RunAsync("functions", "invoke", "hello", "-d", "a", "--data-file", "in.bin"));
        Assert.Equal(6, await _cli.RunAsync("functions", "invoke", "hello", "-H", "no colon"));
    }

    [Fact]
    public async Task Invoke_sends_a_utf8_file_as_text_and_exits_1_when_the_function_answers_400_or_more()
    {
        _cli.SignIn();
        _cli.Link();
        File.WriteAllText(Path.Combine(_cli.Work, "in.json"), "{\"name\":\"Zoë\"}");
        _cli.Api.On(HttpMethod.Post, "/v1/functions/hello/test_invoke", 200,
            $$"""{"run_id":"{{RunId}}","status":404,"headers":{},"body":"nope","body_encoding":"utf8","duration_ms":3,"cold_start":false}""");

        Assert.Equal(1, await _cli.RunAsync("functions", "invoke", "hello", "--data-file", "in.json"));

        var body = JsonNode.Parse(_cli.Api.To(HttpMethod.Post, "/v1/functions/hello/test_invoke")[0].Body!)!;
        Assert.Equal(("{\"name\":\"Zoë\"}", "utf8"), (body["body"]!.GetValue<string>(), body["body_encoding"]!.GetValue<string>()));
        Assert.Equal("nope", _cli.Out.TrimEnd());
        Assert.Contains("hello answered 404 in 3 ms.", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invoke_with_an_agent_token_calls_function_invoke_under_its_rules()
    {
        _cli.SignIn(token: AgentToken);
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/agent_token", 200, Current);
        _cli.Api.On(HttpMethod.Post, "/v1/functions/hello/invoke", 200, Result("ok"));

        Assert.Equal(0, await _cli.RunAsync("functions", "invoke", "hello", "--json"));

        Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/functions/hello/invoke"));
        Assert.Empty(_cli.Api.To(HttpMethod.Post, "/v1/functions/hello/test_invoke"));
        Assert.Equal(RunId, _cli.OutJson["result"]!["run_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Runs_list_filters_by_outcome_and_runs_get_prints_the_lines()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello/runs?limit=5&outcome=ok", 200, $$"""{"data":[{{Run}}],"next_cursor":null}""");
        _cli.Api.On(HttpMethod.Get, $"/v1/functions/hello/runs/{RunId}", 200, Run[..^1] +
            ""","logs":[{"at":"2026-12-10T12:00:00.250Z","stream":"stdout","level":"warn","message":"slow [redacted]","fields":{"ms":900}}],"logs_dropped":2,"logs_complete":true}""");

        Assert.Equal(0, await _cli.RunAsync("functions", "runs", "list", "hello", "--outcome", "ok", "--limit", "5"));
        Assert.Contains($"{RunId}\t2026-12-10 12:00:00Z\tok\t201\t12\tcall\taccount acc_01jf0000000000000000000000", _cli.Out, StringComparison.Ordinal);

        Assert.Equal(0, await _cli.RunAsync("functions", "runs", "get", "hello", RunId));
        Assert.Contains("12:00:00.250 warn  slow [redacted] {\"ms\":900}", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("2 lines were left out", _cli.Out, StringComparison.Ordinal);
        Assert.Equal(2, await _cli.RunAsync("functions", "runs", "list", "hello", "--limit", "0"));
    }

    // Spec 0031, AC-7: a logged line may hold anything; its later lines are set in, so none looks like a line of its own.
    [Fact]
    public async Task A_run_line_reaches_the_terminal_with_no_control_character()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, $"/v1/functions/hello/runs/{RunId}", 200, Run[..^1] +
            ""","logs":[{"at":"2026-12-10T12:00:00.250Z","stream":"stderr","level":"error","message":"a\tb \u001b[2J\n12:00:00.300 info  fine","fields":null}],"logs_dropped":0,"logs_complete":true}""");

        Assert.Equal(0, await _cli.RunAsync("functions", "runs", "get", "hello", RunId));
        Assert.Equal("12:00:00.250 error a\tb \\u001B[2J\n    12:00:00.300 info  fine", _cli.Out[(_cli.Out.IndexOf('\n', StringComparison.Ordinal) + 1)..].TrimEnd());
    }
}
