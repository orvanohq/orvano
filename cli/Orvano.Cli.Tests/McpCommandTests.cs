using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Orvano.Cli.Commands.Mcp;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano mcp</c> (spec 0072): the stdio relay to <c>/mcp</c> with a session agent token.</summary>
public sealed class McpCommandTests : IDisposable
{
    private const string Session = "ora_zyxwvtsrqpnmkjhgfedcba9876543210zyxwvtsrqpnmkjhg";
    private const string Renewed = "ora_abcdefghjkmnpqrstvwxyz0123456789abcdefghjkmnpqrs";
    private const string SessionId = "agt_01jf0000000000000000000001";
    private const string RenewedId = "agt_01jf0000000000000000000002";
    private const string Initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"claude-code","title":"Claude Code","version":"2.0.0"}}}""";
    private const string Initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";

    private readonly TestCli _cli = new();

    public McpCommandTests()
    {
        _cli.SignIn();
        _cli.Link();
    }

    public void Dispose() => _cli.Dispose();

    private static string Issued(string token = Session, string id = SessionId, string expires = "2026-12-08T20:00:00Z", string created = "2026-12-08T12:00:00Z", string name = "Claude Code (orvano mcp)") =>
        $$"""
        {"id":"{{id}}","project_id":"{{TestCli.ProjectId}}","name":"{{name}}","scopes":["database.read","database.write"],
         "dry_run_only":false,"secret_hint":"cdef","status":"live","issued_by":{"id":"acc_01jf0000000000000000000000","name":"Ada"},
         "expires_at":"{{expires}}","revoked_at":null,"revoked_reason":null,"last_used_at":null,"created_at":"{{created}}","updated_at":"{{created}}","token":"{{token}}"}
        """;

    /// <summary>A small <c>/mcp</c>: notifications get 202, requests their method back, <c>initialize</c> a protocol version.</summary>
    private static HttpResponseMessage Mcp(Sent sent)
    {
        var message = JsonNode.Parse(sent.Body!)!.AsObject();
        if (!message.ContainsKey("id"))
        {
            return Empty(202);
        }

        var id = message["id"]!.ToJsonString();
        var method = message["method"]!.GetValue<string>();
        var result = method == "initialize"
            ? """{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"orvano","version":"1.0.0"}}"""
            : $$"""{"method":"{{method}}"}""";

        // Indented on purpose: the relay writes it again as one line.
        return Json(200, $"{{\n  \"jsonrpc\": \"2.0\",\n  \"id\": {id},\n  \"result\": {result}\n}}");
    }

    private void Serve(string issued = "", Func<Sent, HttpResponseMessage>? mcp = null)
    {
        _cli.Api.On(HttpMethod.Post, "/v1/agent_tokens", 201, issued.Length > 0 ? issued : Issued());
        _cli.Api.On(HttpMethod.Post, "/mcp", mcp ?? Mcp);
        _cli.Api.On(HttpMethod.Delete, "/v1/agent_token", _ => Empty(204));
    }

    private string[] Lines => Encoding.UTF8.GetString(_cli.OutBytes.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private JsonObject[] Answers => [.. Lines.Select(l => JsonNode.Parse(l)!.AsObject())];

    private JsonObject AnswerTo(string id) => Answers.Single(a => a["id"]?.ToJsonString() == id);

    private void AssertNoSecrets()
    {
        var all = Encoding.UTF8.GetString(_cli.OutBytes.ToArray()) + _cli.Out + _cli.Error;
        foreach (var secret in (string[])[Session, Renewed, TestCli.Token, TestCli.AgentToken])
        {
            Assert.DoesNotContain(secret, all, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_cli_login_issues_a_session_token_relays_each_line_and_revokes_it_at_the_end()
    {
        Serve();
        _cli.Input = Initialize + "\n" + Initialized + "\n" + """{"jsonrpc":"2.0","id":"two","method":"tools/list"}""" + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp"));

        var issue = Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/agent_tokens"));
        Assert.Equal(TestCli.ProjectId, issue.Header("Orvano-Project"));
        Assert.Equal("Claude Code (orvano mcp)", issue.Json!["name"]!.GetValue<string>());
        var scopes = issue.Json["scopes"]!.AsArray().Select(s => s!.GetValue<string>()).ToList();
        Assert.Equal(17, scopes.Count);
        Assert.DoesNotContain("admin", scopes);
        Assert.False(issue.Json["dry_run_only"]!.GetValue<bool>());
        Assert.Null(issue.Json["expires_in_seconds"]);

        var relayed = _cli.Api.To(HttpMethod.Post, "/mcp");
        Assert.Equal(3, relayed.Count);
        foreach (var sent in relayed)
        {
            Assert.Equal($"Bearer {Session}", sent.Header("Authorization"));
            Assert.Contains("application/json", sent.Header("Accept"), StringComparison.Ordinal);
            Assert.Contains("text/event-stream", sent.Header("Accept"), StringComparison.Ordinal);
            Assert.StartsWith("application/json", sent.Header("Content-Type"), StringComparison.Ordinal);
            Assert.Null(sent.Header("Orvano-Project"));
            Assert.Null(sent.Header("Idempotency-Key"));
            Assert.Null(sent.Header("Origin"));
            Assert.StartsWith("orvano-cli/1.2.3", sent.Header("User-Agent"), StringComparison.Ordinal);
        }

        // The exact bytes go through.
        Assert.Contains(relayed, r => r.Body == Initialize);
        Assert.Equal(2, Lines.Length);
        Assert.Equal("""{"jsonrpc":"2.0","id":"two","result":{"method":"tools/list"}}""", AnswerTo("\"two\"").ToJsonString());
        Assert.Equal("2025-06-18", AnswerTo("1")["result"]!["protocolVersion"]!.GetValue<string>());

        var revoke = Assert.Single(_cli.Api.To(HttpMethod.Delete, "/v1/agent_token"));
        Assert.Equal($"Bearer {Session}", revoke.Header("Authorization"));
        Assert.Contains($"Serving MCP for blog on {TestCli.Url} as agent token {SessionId} (2 scopes), until 2026-12-08 20:00 UTC.", _cli.Error, StringComparison.Ordinal);
        Assert.Empty(_cli.Out);
        Assert.DoesNotContain(Session, File.ReadAllText(_cli.CredentialsPath), StringComparison.Ordinal);
        AssertNoSecrets();
    }

    // covers: AC-11, Session token name (the stateless protocol: no initialize, client info in every request's _meta)
    [Fact]
    public async Task A_stateless_client_names_the_session_from_its_meta_and_gets_no_protocol_header()
    {
        Serve();
        _cli.Input = string.Join('\n',
            """{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"cursor","title":"Cursor","version":"3"}}}}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"other"}}}}""") + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp"));

        var issue = Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/agent_tokens"));
        Assert.Equal("Cursor (orvano mcp)", issue.Json!["name"]!.GetValue<string>());
        var relayed = _cli.Api.To(HttpMethod.Post, "/mcp");
        Assert.All(relayed, r => Assert.Null(r.Header("MCP-Protocol-Version")));
        Assert.Equal(2, relayed.Count);
    }

    [Fact]
    public async Task The_protocol_version_from_an_event_stream_initialize_answer_goes_on_every_later_message()
    {
        Serve(mcp: sent =>
        {
            if (sent.Body!.Contains("initialize", StringComparison.Ordinal))
            {
                var stream = """
                    event: message
                    data: {"jsonrpc":"2.0","method":"notifications/message","params":{"level":"info","data":"hello"}}

                    : a comment
                    data: {"jsonrpc":"2.0","id":1,
                    data: "result":{"protocolVersion":"2025-03-26","capabilities":{},"serverInfo":{"name":"orvano","version":"1"}}}
                    """.ReplaceLineEndings("\r\n");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(stream, Encoding.UTF8, "text/event-stream") };
            }

            return Mcp(sent);
        });
        var input = new ScriptedInput();
        _cli.Stdin = input;
        input.Send(Initialize);
        var run = _cli.RunAsync("mcp");
        await WaitForAsync(() => Lines.Length == 2);
        input.Send("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        input.End();

        Assert.Equal(0, await run);

        var relayed = _cli.Api.To(HttpMethod.Post, "/mcp");
        Assert.Null(relayed[0].Header("MCP-Protocol-Version"));
        Assert.Equal("2025-03-26", relayed[1].Header("MCP-Protocol-Version"));
        Assert.Equal("notifications/message", Answers[0]["method"]!.GetValue<string>());
        Assert.Equal("2025-03-26", Answers[1]["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal(3, Lines.Length);
    }

    [Fact]
    public async Task Lines_that_are_not_one_message_are_answered_by_the_cli_and_never_sent()
    {
        Serve();
        _cli.Input = "﻿" + Initialize + "\r\n"
            + "\n"
            + "not json\n"
            + """[{"jsonrpc":"2.0","id":5,"method":"ping"}]""" + "\n"
            + "\"text\"\n"
            + """{"jsonrpc":"2.0","id":7,"result":{}}""" + "\n"
            + """{"jsonrpc":"2.0","id":null,"method":"ping"}""" + "\n"
            + """{"jsonrpc":"2.0","id":8}""" + "\n"
            + """{"jsonrpc":"2.0","id":"1","method":"ping"}""" + "\n"
            + """{"jsonrpc":"2.0","id":12345678901234567890123,"method":"ping"}""" + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp"));

        var relayed = _cli.Api.To(HttpMethod.Post, "/mcp");
        Assert.Equal(3, relayed.Count);
        Assert.Equal(Initialize, relayed.Single(r => r.Body!.Contains("initialize", StringComparison.Ordinal)).Body);
        var errors = Answers.Where(a => a.ContainsKey("error")).ToList();
        Assert.Equal(5, errors.Count);
        Assert.Equal(1, errors.Count(e => e["error"]!["code"]!.GetValue<int>() == -32700 && e["id"] is null));
        Assert.Equal(2, errors.Count(e => e["error"]!["message"]!.GetValue<string>() == "Invalid request: send one JSON-RPC message object per line."));
        Assert.Equal(1, errors.Count(e => e["error"]!["message"]!.GetValue<string>() == "Invalid request." && e["id"] is null));
        Assert.Equal(1, errors.Count(e => e["error"]!["message"]!.GetValue<string>() == "Invalid request." && e["id"]?.ToJsonString() == "8"));

        // "1" and 1 are different ids, and a long number keeps every digit.
        Assert.Equal("ping", AnswerTo("\"1\"")["result"]!["method"]!.GetValue<string>());
        Assert.NotNull(AnswerTo("1")["result"]);
        Assert.Contains(Lines, l => l.Contains("12345678901234567890123", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_line_over_16_MiB_is_refused_and_the_next_line_still_runs()
    {
        Serve();
        var big = new string('a', McpRelay.MaxLineBytes + 10);
        _cli.Input = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"params\":{\"x\":\"" + big + "\"}}\n" + """{"jsonrpc":"2.0","id":2,"method":"ping"}""" + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp"));

        var refused = Answers.Single(a => a.ContainsKey("error"));
        Assert.Equal(-32600, refused["error"]!["code"]!.GetValue<int>());
        Assert.Equal("Invalid request: a message may be at most 16 MiB.", refused["error"]!["message"]!.GetValue<string>());
        Assert.Single(_cli.Api.To(HttpMethod.Post, "/mcp"));
        Assert.Equal("ping", AnswerTo("2")["result"]!["method"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_cancel_aborts_a_request_in_flight_and_it_is_never_answered_and_a_repeated_id_is_refused()
    {
        Serve();
        var started = new TaskCompletionSource();
        var aborted = new TaskCompletionSource();
        _cli.Api.Before = async (sent, cancellationToken) =>
        {
            if (sent.Body?.Contains("\"slow\"", StringComparison.Ordinal) == true)
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    aborted.TrySetResult();
                    throw;
                }
            }
        };
        var input = new ScriptedInput();
        _cli.Stdin = input;
        input.Send("""{"jsonrpc":"2.0","id":"a","method":"tools/call","params":{"name":"slow"}}""");
        var run = _cli.RunAsync("mcp");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        input.Send("""{"jsonrpc":"2.0","id":"a","method":"ping"}""");
        await WaitForAsync(() => Lines.Length == 1);
        input.Send("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":"a","reason":"user"}}""");
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        input.Send("""{"jsonrpc":"2.0","id":"b","method":"ping"}""");
        input.End();

        Assert.Equal(0, await run);

        Assert.Equal("Invalid request: this id is already in flight.", Answers[0]["error"]!["message"]!.GetValue<string>());
        Assert.Equal("\"a\"", Answers[0]["id"]!.ToJsonString());
        Assert.Equal(2, Lines.Length);
        Assert.Equal("ping", AnswerTo("\"b\"")["result"]!["method"]!.GetValue<string>());

        // The cancel itself never reaches the server.
        Assert.DoesNotContain(_cli.Api.To(HttpMethod.Post, "/mcp"), r => r.Body!.Contains("notifications/cancelled", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Twenty_requests_at_once_are_all_answered()
    {
        Serve();
        var open = 0;
        var most = 0;
        _cli.Api.Before = async (sent, cancellationToken) =>
        {
            var now = Interlocked.Increment(ref open);
            InterlockedMax(ref most, now);
            await Task.Delay(50, cancellationToken);
            Interlocked.Decrement(ref open);
        };
        _cli.Input = string.Concat(Enumerable.Range(1, 20).Select(i => $$"""{"jsonrpc":"2.0","id":{{i}},"method":"ping"}""" + "\n"));

        Assert.Equal(0, await _cli.RunAsync("mcp"));

        Assert.Equal(20, Lines.Length);
        Assert.Equal(Enumerable.Range(1, 20).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)).Order(), Answers.Select(a => a["id"]!.ToJsonString()).Order());
        Assert.InRange(most, 1, McpRelay.MaxInFlight);
        Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/agent_tokens"));
    }

    [Fact]
    public async Task An_expired_answer_renews_the_token_and_sends_the_message_once_more()
    {
        Serve(mcp: sent => sent.Header("Authorization") == $"Bearer {Session}"
            ? Problem(401, "agent_token.expired", "The agent token has expired.", "Issue a new one.")
            : Mcp(sent));
        _cli.Api.On(HttpMethod.Post, "/v1/agent_tokens", 201, Issued(Renewed, RenewedId));
        _cli.Input = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""" + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp"));

        Assert.Equal(2, _cli.Api.To(HttpMethod.Post, "/v1/agent_tokens").Count);
        Assert.Equal(new[] { "Bearer " + Session, "Bearer " + Renewed }, _cli.Api.To(HttpMethod.Post, "/mcp").Select(r => r.Header("Authorization")));
        Assert.Equal("tools/list", AnswerTo("1")["result"]!["method"]!.GetValue<string>());
        Assert.Contains($"Renewed the session's agent token: now {RenewedId}", _cli.Error, StringComparison.Ordinal);
        AssertNoSecrets();
    }

    [Fact]
    public async Task A_token_ending_soon_is_renewed_before_the_next_message_and_both_are_revoked_at_the_end()
    {
        Serve(Issued(expires: "2026-12-08T12:04:00Z", created: "2026-12-08T04:04:00Z"));
        _cli.Api.On(HttpMethod.Post, "/v1/agent_tokens", 201, Issued(Renewed, RenewedId));
        var input = new ScriptedInput();
        _cli.Stdin = input;
        input.Send("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        var run = _cli.RunAsync("mcp");
        await WaitForAsync(() => Lines.Length == 1);
        input.Send("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        input.End();

        Assert.Equal(0, await run);

        Assert.Equal(new[] { "Bearer " + Session, "Bearer " + Renewed }, _cli.Api.To(HttpMethod.Post, "/mcp").Select(r => r.Header("Authorization")));
        Assert.Equal(new[] { "Bearer " + Session, "Bearer " + Renewed }.Order(), _cli.Api.To(HttpMethod.Delete, "/v1/agent_token").Select(r => r.Header("Authorization")).Order());
    }

    [Fact]
    public async Task A_revoked_session_answers_the_request_issues_nothing_more_and_exits_3()
    {
        Serve(mcp: sent => sent.Body!.Contains("\"id\":2", StringComparison.Ordinal)
            ? Problem(401, "agent_token.revoked", "The agent token was revoked.", "Ask a person for a new one.")
            : Mcp(sent));
        var input = new ScriptedInput();
        _cli.Stdin = input;
        input.Send("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        var run = _cli.RunAsync("mcp");
        await WaitForAsync(() => Lines.Length == 1);
        input.Send("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");

        Assert.Equal(3, await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        var refused = AnswerTo("2");
        Assert.Equal(-32000, refused["error"]!["code"]!.GetValue<int>());
        Assert.Equal("agent_token.revoked", refused["error"]!["data"]!["code"]!.GetValue<string>());
        Assert.Equal(401, refused["error"]!["data"]!["status"]!.GetValue<int>());
        Assert.Equal("The agent token was revoked. Ask a person for a new one.", refused["error"]!["message"]!.GetValue<string>());
        Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/agent_tokens"));
        Assert.Contains("This session's agent token was revoked. Restart orvano mcp in your editor to start a new session.", _cli.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Could not revoke", _cli.Error, StringComparison.Ordinal);
        input.End();
    }

    [Fact]
    public async Task A_refused_issue_answers_the_request_and_the_next_message_tries_again()
    {
        _cli.Api.On(HttpMethod.Post, "/v1/agent_tokens",
            _ => Problem(409, "agent_token.limit_reached", "The project has 100 live agent tokens.", "Revoke one you no longer use."),
            _ => Json(201, Issued()));
        _cli.Api.On(HttpMethod.Post, "/mcp", Mcp);
        _cli.Api.On(HttpMethod.Delete, "/v1/agent_token", _ => Empty(204));
        var input = new ScriptedInput();
        _cli.Stdin = input;
        input.Send(Initialize);
        var run = _cli.RunAsync("mcp");
        await WaitForAsync(() => Lines.Length == 1);
        input.Send("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        input.End();

        Assert.Equal(0, await run);

        var refused = AnswerTo("1")["error"]!;
        Assert.Equal("agent_token.limit_reached", refused["data"]!["code"]!.GetValue<string>());
        Assert.Equal("Revoke one you no longer use.", refused["data"]!["hint"]!.GetValue<string>());
        Assert.Equal(409, refused["data"]!["status"]!.GetValue<int>());
        Assert.Equal("ping", AnswerTo("2")["result"]!["method"]!.GetValue<string>());
        Assert.Contains("Could not issue the session's agent token: agent_token.limit_reached. Revoke one you no longer use.", _cli.Error, StringComparison.Ordinal);

        // The name comes from the first relayed message, even when its issue failed.
        Assert.All(_cli.Api.To(HttpMethod.Post, "/v1/agent_tokens"), r => Assert.Equal("Claude Code (orvano mcp)", r.Json!["name"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Failures_from_mcp_become_json_rpc_errors_and_a_tool_call_says_it_may_have_run()
    {
        Serve(mcp: sent =>
        {
            var body = sent.Body!;
            if (body.Contains("tools/call", StringComparison.Ordinal))
            {
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "ended");
            }

            if (body.Contains("\"id\":2", StringComparison.Ordinal))
            {
                return Problem(404, "route.not_found", "No route.", "Check the URL.");
            }

            if (body.Contains("\"id\":3", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\"}\n\n", Encoding.UTF8, "text/event-stream") };
            }

            if (body.Contains("notifications/initialized", StringComparison.Ordinal))
            {
                return Problem(429, "request.rate_limited", "Slow down.", retryAfter: 4);
            }

            return Mcp(sent);
        });
        _cli.Input = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"x"}}""" + "\n"
            + """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""" + "\n"
            + """{"jsonrpc":"2.0","id":3,"method":"ping"}""" + "\n"
            + Initialized + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp"));

        var network = AnswerTo("1")["error"]!;
        Assert.Equal("cli.network", network["data"]!["code"]!.GetValue<string>());
        Assert.EndsWith("The call may or may not have run: check before you call it again.", network["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Single(_cli.Api.To(HttpMethod.Post, "/mcp"), r => r.Body!.Contains("tools/call", StringComparison.Ordinal));
        var off = AnswerTo("2")["error"]!;
        Assert.Equal("route.not_found", off["data"]!["code"]!.GetValue<string>());
        Assert.Equal("req_test", off["data"]!["request_id"]!.GetValue<string>());
        Assert.Equal("cli.unexpected", AnswerTo("3")["error"]!["data"]!["code"]!.GetValue<string>());
        Assert.Contains(Answers, a => a["method"]?.GetValue<string>() == "notifications/progress");
        Assert.Contains("A notifications/initialized notification was refused: HTTP 429 request.rate_limited.", _cli.Error, StringComparison.Ordinal);
        Assert.Equal(4, Lines.Length);
    }

    // covers: AC-10 (a closed stdout ends the session like the end of input)
    [Fact]
    public async Task A_closed_stdout_stops_reading_revokes_and_exits_0()
    {
        Serve();
        _cli.Stdout = () => new ClosedPipe();
        var input = new ScriptedInput();
        _cli.Stdin = input;
        input.Send(Initialize);

        // The input never ends: only the failed write stops the run.
        Assert.Equal(0, await _cli.RunAsync("mcp").WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Single(_cli.Api.To(HttpMethod.Delete, "/v1/agent_token"));
        AssertNoSecrets();
    }

    // covers: AC-10 (a failed revoke is reported by its ID and the command still exits)
    [Fact]
    public async Task A_failed_revoke_names_the_token_id_and_how_to_revoke_it_and_still_exits_0()
    {
        // Answers go in the order they were added, so this one comes before Serve's 204.
        _cli.Api.On(HttpMethod.Delete, "/v1/agent_token", _ => Problem(503, "server.unavailable", "The server is busy.", "Try again."));
        Serve();
        _cli.Input = Initialize + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp"));

        Assert.Contains(SessionId, _cli.Error, StringComparison.Ordinal);
        Assert.Contains($"orvano agent-tokens revoke {SessionId}", _cli.Error, StringComparison.Ordinal);
        AssertNoSecrets();
    }

    // covers: AC-10 (a token that already ended needs no revoke and says nothing)
    [Theory]
    [InlineData("agent_token.revoked")]
    [InlineData("agent_token.expired")]
    [InlineData("agent_token.issuer_inactive")]
    public async Task A_revoke_of_a_token_that_already_ended_is_silent(string code)
    {
        _cli.Api.On(HttpMethod.Delete, "/v1/agent_token", _ => Problem(401, code, "Ended.", "None."));
        Serve();
        _cli.Input = Initialize + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp"));

        Assert.Single(_cli.Api.To(HttpMethod.Delete, "/v1/agent_token"));

        Assert.DoesNotContain("Could not revoke", _cli.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("agent-tokens revoke", _cli.Error, StringComparison.Ordinal);
    }

    // covers: AC-8 (one resend only: a second expired answer is the answer)
    [Fact]
    public async Task A_second_expired_answer_after_renewal_is_answered_and_never_loops()
    {
        Serve(mcp: _ => Problem(401, "agent_token.expired", "The agent token has expired.", "Issue a new one."));
        _cli.Api.On(HttpMethod.Post, "/v1/agent_tokens", 201, Issued(Renewed, RenewedId));
        _cli.Input = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""" + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp"));

        Assert.Equal(2, _cli.Api.To(HttpMethod.Post, "/mcp").Count);
        Assert.Equal(2, _cli.Api.To(HttpMethod.Post, "/v1/agent_tokens").Count);
        Assert.Equal("agent_token.expired", AnswerTo("1")["error"]!["data"]!["code"]!.GetValue<string>());
        Assert.Single(Lines);
        AssertNoSecrets();
    }

    // covers: AC-9 (an issuer who left ends the session too, worded "ended")
    [Fact]
    public async Task An_inactive_issuer_ends_the_session_with_3()
    {
        Serve(mcp: _ => Problem(401, "agent_token.issuer_inactive", "The person who issued this token is no longer a member.", "Ask a member for a new one."));
        var input = new ScriptedInput();
        _cli.Stdin = input;
        input.Send("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");

        Assert.Equal(3, await _cli.RunAsync("mcp").WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Equal("agent_token.issuer_inactive", AnswerTo("1")["error"]!["data"]!["code"]!.GetValue<string>());
        Assert.Contains("This session's agent token was ended. Restart orvano mcp in your editor to start a new session.", _cli.Error, StringComparison.Ordinal);
        Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/agent_tokens"));
        input.End();
    }

    // covers: AC-9 (an agent token the person gave cannot be renewed, so its expiry ends the session)
    [Fact]
    public async Task An_expired_agent_token_credential_ends_the_session_with_3_and_issues_nothing()
    {
        _cli.SignInAgent();
        _cli.Api.On(HttpMethod.Post, "/mcp", _ => Problem(401, "agent_token.expired", "The agent token has expired.", "Issue a new one."));
        var input = new ScriptedInput();
        _cli.Stdin = input;
        input.Send("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");

        Assert.Equal(3, await _cli.RunAsync("mcp").WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Equal("agent_token.expired", AnswerTo("1")["error"]!["data"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.To(HttpMethod.Post, "/v1/agent_tokens"));
        Assert.Empty(_cli.Api.To(HttpMethod.Delete, "/v1/agent_token"));
        Assert.Contains("This session's agent token was ended.", _cli.Error, StringComparison.Ordinal);
        input.End();
    }

    // covers: AC-6 (a notification that meets a failed issue is dropped: nothing on stdout, nothing relayed)
    [Fact]
    public async Task A_notification_that_meets_a_failed_issue_is_dropped()
    {
        _cli.Api.On(HttpMethod.Post, "/v1/agent_tokens", 403, """{"type":"about:blank","title":"Role required","status":403,"code":"auth.role_required","detail":"You need the developer role.","hint":"Ask an admin.","request_id":"req_test"}""");
        _cli.Input = Initialized + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp"));

        Assert.Empty(Lines);
        Assert.Empty(_cli.Api.To(HttpMethod.Post, "/mcp"));
        Assert.Contains("Could not issue the session's agent token: auth.role_required.", _cli.Error, StringComparison.Ordinal);
    }

    // covers: AC-12 (a JSON answer with a byte order mark is one line; a part that is not JSON is skipped and named on stderr)
    [Fact]
    public async Task Answers_drop_a_byte_order_mark_and_skip_a_part_that_is_not_json()
    {
        Serve(mcp: sent => sent.Body!.Contains("\"id\":1", StringComparison.Ordinal)
            ? Json(200, "﻿{\"jsonrpc\":\"2.0\",\n\"id\":1,\n\"result\":{\"ok\":true}}")
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: not json\n\ndata: {\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{}}\n\n", Encoding.UTF8, "text/event-stream"),
            });
        _cli.Input = """{"jsonrpc":"2.0","id":1,"method":"ping"}""" + "\n" + """{"jsonrpc":"2.0","id":2,"method":"ping"}""" + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp"));

        Assert.Equal("""{"jsonrpc":"2.0","id":1,"result":{"ok":true}}""", AnswerTo("1").ToJsonString());
        Assert.NotNull(AnswerTo("2")["result"]);
        Assert.Equal(2, Lines.Length);
        Assert.DoesNotContain("not json", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("ping", _cli.Error, StringComparison.Ordinal);
    }

    // covers: AC-5 (a server value in a stderr line loses its control characters, so it cannot drive the terminal)
    [Fact]
    public async Task A_hint_from_the_server_reaches_stderr_without_control_characters()
    {
        _cli.Api.On(HttpMethod.Post, "/v1/agent_tokens", _ => Problem(409, "agent_token.limit_reached", "Full.", "Revoke one\u001b[2J‮now."));
        _cli.Input = Initialize + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp"));

        Assert.Contains("Revoke one[2Jnow.", _cli.Error, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', _cli.Error);
        Assert.DoesNotContain('‮', _cli.Error);
    }

    // covers: AC-4 (the flags shape the issued token)
    [Fact]
    public async Task The_flags_set_the_issued_token_name_scopes_lifetime_and_dry_run_only()
    {
        Serve(issued: Issued(name: "My editor"));
        _cli.Input = Initialize + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp", "--name", "My editor", "--scope", "database.read", "--scope", "storage.write", "--expires-in", "2h", "--dry-run-only"));

        var issue = Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/agent_tokens")).Json!;
        Assert.Equal("My editor", issue["name"]!.GetValue<string>());
        Assert.Equal(["database.read", "storage.write"], issue["scopes"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.Equal(7200, issue["expires_in_seconds"]!.GetValue<int>());
        Assert.True(issue["dry_run_only"]!.GetValue<bool>());
        Assert.Null(_cli.Api.To(HttpMethod.Post, "/v1/agent_tokens")[0].Header("Orvano-Dry-Run"));
    }

    // covers: AC-4 (an issue is a normal change: it carries an Idempotency-Key, and a relayed line never does)
    [Fact]
    public async Task The_issue_carries_an_idempotency_key()
    {
        Serve();
        _cli.Input = Initialize + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp"));

        Assert.NotNull(Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/agent_tokens")).Header("Idempotency-Key"));
    }

    [Fact]
    public async Task An_agent_token_is_used_as_it_is_never_issued_and_never_revoked()
    {
        _cli.SignInAgent();
        _cli.Api.On(HttpMethod.Post, "/mcp", Mcp);
        _cli.Input = Initialize + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp"));

        Assert.Equal($"Bearer {TestCli.AgentToken}", Assert.Single(_cli.Api.To(HttpMethod.Post, "/mcp")).Header("Authorization"));
        Assert.Empty(_cli.Api.To(HttpMethod.Post, "/v1/agent_tokens"));
        Assert.Empty(_cli.Api.To(HttpMethod.Delete, "/v1/agent_token"));
        Assert.Contains($"Serving MCP for blog on {TestCli.Url} with your agent token agt_01jf0000000000000000000000.", _cli.Error, StringComparison.Ordinal);
        AssertNoSecrets();
    }

    [Theory]
    [InlineData("--scope", "database.read")]
    [InlineData("--name", "Mine")]
    [InlineData("--expires-in", "1h")]
    [InlineData("--dry-run-only", null)]
    public async Task An_agent_token_refuses_the_flags_that_shape_an_issued_token(string flag, string? value)
    {
        _cli.SignInAgent();
        _cli.Terminal = true;

        Assert.Equal(2, await _cli.RunAsync(value is null ? ["mcp", flag] : ["mcp", flag, value]));

        Assert.Contains("You are signed in with an agent token, which orvano mcp uses as it is.", _cli.Error, StringComparison.Ordinal);
        Assert.Empty(_cli.Api.To(HttpMethod.Post, "/mcp"));
    }

    [Fact]
    public async Task Unknown_scopes_a_bad_lifetime_and_a_bad_name_stop_before_any_call()
    {
        _cli.Terminal = true;
        Assert.Equal(2, await _cli.RunAsync("mcp", "--scope", "database.read", "--scope", "nope", "--scope", "auth.forward_client_ip"));
        Assert.Contains("nope, auth.forward_client_ip are not agent scopes.", _cli.Error, StringComparison.Ordinal);
        Assert.Equal(2, await _cli.RunAsync("mcp", "--expires-in", "soon"));
        Assert.Equal(2, await _cli.RunAsync("mcp", "--name", new string('n', 64)));
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task A_start_failure_answers_the_first_request_with_the_reason()
    {
        File.Delete(_cli.CredentialsPath);
        _cli.Env["ORVANO_URL"] = TestCli.Url;
        _cli.Input = Initialize + "\n";

        Assert.Equal(3, await _cli.RunAsync("mcp", "--json"));

        var answer = Assert.Single(Answers);
        Assert.Equal("1", answer["id"]!.ToJsonString());
        Assert.Equal("cli.not_signed_in", answer["error"]!["data"]!["code"]!.GetValue<string>());
        Assert.Equal("cli.not_signed_in", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_terminal_stdin_gets_a_notice_on_stderr_and_stdout_stays_empty()
    {
        Serve();
        _cli.Terminal = true;

        Assert.Equal(0, await _cli.RunAsync("mcp", "--json"));

        Assert.Contains("orvano mcp talks MCP on standard input and output.", _cli.Error, StringComparison.Ordinal);
        Assert.Empty(_cli.OutBytes.ToArray());
        Assert.Empty(_cli.Out);
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task Dry_run_previews_the_session_token_and_serves_nothing()
    {
        _cli.Api.On(HttpMethod.Post, "/v1/agent_tokens", 200, global::Orvano.Cli.Tests.Support.Answers.DryRun(Issued(name: "orvano mcp").Replace($"\"{Session}\"", "null", StringComparison.Ordinal)));
        _cli.Input = Initialize + "\n";

        Assert.Equal(0, await _cli.RunAsync("mcp", "--dry-run", "--scope", "database.read", "--expires-in", "2h"));

        var preview = Assert.Single(_cli.Api.Requests);
        Assert.Equal("true", preview.Header("Orvano-Dry-Run"));
        Assert.Equal("orvano mcp", preview.Json!["name"]!.GetValue<string>());
        Assert.Equal(7200, preview.Json["expires_in_seconds"]!.GetValue<long>());
        Assert.Equal($"Dry run: orvano mcp would serve blog on {TestCli.Url} as a new agent token with database.read, database.write, until 2026-12-08 20:00 UTC. Nothing was issued.\n", _cli.Out);
        Assert.Empty(_cli.OutBytes.ToArray());

        Assert.Equal(0, await _cli.RunAsync("mcp", "--dry-run", "--json"));
        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.False(_cli.OutJson["issued"]!.GetValue<bool>());
        Assert.Null(_cli.OutJson["agent_token"]!["id"]);
        Assert.Equal(TestCli.ProjectId, _cli.OutJson["project"]!["id"]!.GetValue<string>());
        Assert.Equal(17, _cli.Api.To(HttpMethod.Post, "/v1/agent_tokens")[1].Json!["scopes"]!.AsArray().Count);
    }

    [Fact]
    public async Task Dry_run_with_an_agent_token_names_it()
    {
        _cli.SignInAgent();

        Assert.Equal(0, await _cli.RunAsync("mcp", "--dry-run"));

        Assert.Equal($"Dry run: orvano mcp would serve blog on {TestCli.Url} with your agent token agt_01jf0000000000000000000000, until 2026-12-08 20:00 UTC.\n", _cli.Out);
    }

    [Fact]
    public async Task An_interrupt_cancels_what_is_in_flight_revokes_and_exits_130()
    {
        Serve();
        _cli.Api.Before = async (sent, cancellationToken) =>
        {
            if (sent.Path == "/mcp")
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        };
        var input = new ScriptedInput();
        _cli.Stdin = input;
        input.Send("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        _cli.InterruptAfter = TimeSpan.FromMilliseconds(500);

        Assert.Equal(130, await _cli.RunAsync("mcp"));

        Assert.Single(_cli.Api.To(HttpMethod.Delete, "/v1/agent_token"));
        Assert.Empty(Lines);
    }

    // AC-10: a token the server makes while the command stops is revoked like any other.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_while_the_token_is_being_issued_still_revokes_it(bool interrupted)
    {
        Serve();
        var input = new ScriptedInput();
        _cli.Stdin = input;
        _cli.Api.Before = async (sent, cancellationToken) =>
        {
            if (sent.Path == "/v1/agent_tokens")
            {
                // The stop comes first; the server's answer is on its way already.
                if (interrupted)
                {
                    _cli.Interrupt();
                }
                else
                {
                    input.Send("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1}}""");
                    input.End();
                }

                await Task.Delay(300, cancellationToken);
            }
        };
        input.Send("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");

        Assert.Equal(interrupted ? 130 : 0, await _cli.RunAsync("mcp"));

        Assert.Equal($"Bearer {Session}", Assert.Single(_cli.Api.To(HttpMethod.Delete, "/v1/agent_token")).Header("Authorization"));
        AssertNoSecrets();
    }

    // AC-10: an issue that is not answered in time says so, since nothing can revoke what it may have made.
    [Fact]
    public async Task A_stop_gives_up_on_an_unanswered_issue_and_says_so()
    {
        Serve();
        _cli.Api.Before = async (sent, cancellationToken) =>
        {
            if (sent.Path == "/v1/agent_tokens")
            {
                _cli.Interrupt();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        };
        var input = new ScriptedInput();
        _cli.Stdin = input;
        input.Send("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");

        Assert.Equal(130, await _cli.RunAsync("mcp"));

        Assert.Empty(_cli.Api.To(HttpMethod.Delete, "/v1/agent_token"));
        Assert.Contains("orvano agent-tokens list", _cli.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "orvano mcp")]
    [InlineData("Claude Code", "Claude Code (orvano mcp)")]
    [InlineData("  Cursor \t  IDE \n", "Cursor IDE (orvano mcp)")]
    [InlineData("Evil‮​name\u0007", "Evilname (orvano mcp)")]
    [InlineData("​\u0000", "orvano mcp")]
    public void The_session_token_name_is_a_clean_label(string? client, string expected) =>
        Assert.Equal(expected, SessionToken.NameFor(client));

    [Fact]
    public void A_long_client_name_is_cut_without_splitting_a_character()
    {
        var name = SessionToken.NameFor(new string('x', 49) + "👍👍");
        Assert.Equal(new string('x', 49) + " (orvano mcp)", name);
        Assert.True(name.Length <= 63);
    }

    [Fact]
    public void Event_streams_split_on_every_line_ending_and_keep_the_last_event()
    {
        Assert.Equal(["a\nb", "c", "d"], SseReader.Events("﻿data: a\rdata:b\r\n\r\n: note\nevent: x\nid: 1\ndata: c\n\nretry: 5\n\ndata: d"));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting for the relay.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Standard output whose reader went away: every write fails as a closed pipe does.</summary>
    private sealed class ClosedPipe : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new IOException("Broken pipe.");

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("Broken pipe.");

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("Broken pipe.");
    }

    /// <summary>Standard input the test writes line by line, ended by <see cref="End"/>.</summary>
    private sealed class ScriptedInput : Stream
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();
        private byte[] _current = [];
        private int _offset;

        public void Send(string line) => _chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(line + "\n"));

        public void End() => _chunks.Writer.TryComplete();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset >= _current.Length)
            {
                if (!await _chunks.Reader.WaitToReadAsync(cancellationToken))
                {
                    return 0;
                }

                _current = await _chunks.Reader.ReadAsync(cancellationToken);
                _offset = 0;
            }

            var count = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
