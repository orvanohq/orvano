using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Modules.Usage.Counting;
using Orvano.Wire.Api;
using Orvano.Wire.Sandbox;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CallTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The call path of spec 0062 through both surfaces, against a fake executor.</summary>
public sealed class FunctionCallTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] Guests = ["guests"];
    private static readonly string[] ProBeta = ["pro", "beta"];
    private static readonly string[] AnyCaller = ["any"];
    private static readonly string[] UsersGuests = ["users", "guests"];

    [Fact]
    public async Task A_guest_calls_an_open_function_on_fn_and_gets_its_filtered_answer_and_a_run() // covers: AC-2, AC-5, AC-6, AC-11, AC-13, AC-14
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo(201) };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Calls", Cancel);
        var functionId = await client.DeployedAsync(host, admin, project, ["any"]);

        using var request = Call(HttpMethod.Post, project, "hello/orders/42%2F7?x=1&y=%20", body: "hi there");
        request.Headers.TryAddWithoutValidation("Cookie", "a=b");
        request.Headers.TryAddWithoutValidation("Orvano-User-Id", "usr_forged");
        request.Headers.TryAddWithoutValidation("orvano_dry_run", "true");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "1.2.3.4");
        request.Headers.TryAddWithoutValidation("X-Custom", "one");
        using var response = await client.SendAsync(request, Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);

        var sent = Assert.Single(executor.Invocations);
        var headers = sent.Request.Headers!;
        Assert.Equal("POST", sent.Request.Method);
        Assert.Equal("/orders/42%2F7", sent.Request.Path);
        Assert.Equal("x=1&y=%20", sent.Request.Query);
        Assert.Equal("hi there", Encoding.UTF8.GetString(Convert.FromBase64String(sent.Request.BodyBase64!)));
        Assert.Equal("one", headers["X-Custom"]);
        Assert.Equal("http", headers["Orvano-Trigger"]);
        Assert.Equal("guest", headers["Orvano-Caller"]);
        Assert.StartsWith("run_", headers["Orvano-Run"], StringComparison.Ordinal);
        Assert.StartsWith("orf_", headers["Orvano-Key"], StringComparison.Ordinal);
        Assert.False(headers.ContainsKey("Orvano-User-Id"));
        Assert.False(headers.ContainsKey("Orvano-Caller-Id"));
        Assert.DoesNotContain(headers.Keys, h => h.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
            || h.Equals("X-Forwarded-For", StringComparison.OrdinalIgnoreCase) || h.Equals("orvano_dry_run", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("http://orvano.internal", sent.Env!["ORVANO_API_URL"]);
        Assert.Equal(project, sent.Env["ORVANO_PROJECT_ID"]);
        Assert.Equal("hello", sent.Env["ORVANO_FUNCTION"]);
        Assert.Equal(functionId, sent.Env["ORVANO_FUNCTION_ID"]);

        // AC-6: the allowlist, the redaction of the key, and the fixed headers.
        var key = headers["Orvano-Key"];
        Assert.DoesNotContain(key, text, StringComparison.Ordinal);
        Assert.Contains("[redacted]", text, StringComparison.Ordinal);
        Assert.Equal("[redacted]", response.Headers.GetValues("X-Echo").Single());
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.False(response.Headers.Contains("Orvano-Thing"));
        Assert.Equal("sandbox; default-src 'none'; frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(headers["Orvano-Run"], response.Headers.GetValues("Orvano-Run").Single());
        Assert.Single(response.Headers.GetValues("Orvano-Request-Id"));
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        // AC-11, AC-14: the run, its shaped and redacted logs, and no path or key in the row.
        Assert.Equal(["ok http guest 1"], await RunsAsync(owner, project));
        var run = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello/runs/" + headers["Orvano-Run"], admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("ok", run.GetProperty("outcome").GetString());
        Assert.Equal(201, run.GetProperty("status").GetInt32());
        Assert.Equal(JsonValueKind.Null, run.GetProperty("caller_id").ValueKind);
        var logs = run.GetProperty("logs");
        Assert.Equal("plain line with key [redacted]", logs[0].GetProperty("message").GetString());
        Assert.Equal("info", logs[0].GetProperty("level").GetString());
        Assert.Equal("structured", logs[1].GetProperty("message").GetString());
        Assert.Equal("warn", logs[1].GetProperty("level").GetString());
        Assert.Equal("u1", logs[1].GetProperty("fields").GetProperty("user").GetString());
        Assert.True(run.GetProperty("logs_complete").GetBoolean());
        var row = await TenancyTestHelpers.ScalarAsync<string>(owner, "SELECT row_to_json(r)::text FROM functions.runs r", Cancel);
        Assert.DoesNotContain("orders", row!, StringComparison.Ordinal);
        Assert.DoesNotContain(key, row!, StringComparison.Ordinal);

        var list = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello/runs?outcome=ok", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var item = Assert.Single(list.GetProperty("data").EnumerateArray());
        Assert.False(item.TryGetProperty("logs", out _));
        var none = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello/runs?outcome=timeout", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Empty(none.GetProperty("data").EnumerateArray());
    }

    [Theory]
    [InlineData("raw \0 nul", "raw \uFFFD nul")]
    [InlineData("""{"message":"escaped \u0000","k\u0000":"v\u0000"}""", "escaped \uFFFD")]
    [InlineData("""{"message":"backslash","path":"C:\\u0000"}""", "backslash")]
    [InlineData("""{"message":"big","n":1e400000}""", "big")]
    [InlineData("""{"message":"small","n":1e-20000}""", "small")]
    [InlineData("deep", null)]
    public async Task A_log_line_postgres_refuses_costs_neither_the_answer_nor_the_run_its_logs_or_its_usage(string line, string? message) // covers: AC-11, AC-13
    {
        if (message is null)
        {
            line = message = "{\"message\":\"deep\",\"a\":" + new string('[', 62) + new string(']', 62) + "}";
        }

        var executor = new FakeExecutor
        {
            InvokeBehavior = async request => await Echo()(request) with
            {
                Logs = [new SandboxLogLine(DateTimeOffset.UtcNow, "stdout", line), new SandboxLogLine(DateTimeOffset.UtcNow, "stdout", "next")],
            },
        };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Odd lines", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);

        using var response = await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["ok http guest 1"], await RunsAsync(owner, project));
        var run = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello/runs/" + response.Headers.GetValues("Orvano-Run").Single(), admin, project), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal([message, "next"], run.GetProperty("logs").EnumerateArray().Select(l => l.GetProperty("message").GetString()));
        await host.FlushLogsAsync();
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM logs.entries WHERE service = 'functions' AND stream IS NOT NULL", Cancel));
        await host.Services.GetRequiredService<UsageFlusher>().FlushNowAsync(Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT sum(function_runs)::bigint FROM usage.hours", Cancel));
    }

    [Theory]
    [InlineData(1, 400)]
    [InlineData(400, 16)]
    public async Task A_runs_log_reads_back_at_most_four_times_its_limit_with_its_long_numbers_as_strings(int lines, int numbers) // covers: AC-13
    {
        var line = "{\"message\":\"m\",\"n\":[" + string.Join(',', Enumerable.Repeat("1e999", numbers)) + "],\"ok\":1.5e-7}";
        var executor = new FakeExecutor
        {
            InvokeBehavior = async request => await Echo()(request) with
            {
                Logs = [.. Enumerable.Repeat(new SandboxLogLine(DateTimeOffset.UtcNow, "stdout", line), lines)],
            },
        };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Long numbers", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);

        using var response = await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await host.FlushLogsAsync();

        var run = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello/runs/" + response.Headers.GetValues("Orvano-Run").Single(), admin, project), Cancel),
            HttpStatusCode.OK, Cancel);
        var logs = run.GetProperty("logs").EnumerateArray().ToList();
        var entry = await ScalarAsync<int>(owner, "SELECT max(length(fields::text)) FROM logs.entries WHERE service = 'functions' AND stream IS NOT NULL", Cancel);
        var stored = logs.Sum(l => l.GetProperty("fields").GetRawText().Length);
        Assert.True(stored <= 4 * 65_536 && entry <= 4 * 4_096, $"The run's fields read back as {stored} characters, one entry's as {entry}.");
        Assert.Equal(lines, logs.Count);
        Assert.Equal((long)lines, await ScalarAsync<long>(owner, "SELECT count(*) FROM logs.entries WHERE service = 'functions' AND stream IS NOT NULL AND fields IS NOT NULL", Cancel));
        Assert.All(logs, l => Assert.Equal("m", l.GetProperty("message").GetString()));
        Assert.Equal("1e999", logs[0].GetProperty("fields").GetProperty("n")[0].GetString());
        Assert.Equal(JsonValueKind.Number, logs[0].GetProperty("fields").GetProperty("ok").ValueKind);
    }

    [Fact]
    public async Task A_log_line_that_is_no_text_costs_neither_the_answer_nor_the_run() // covers: AC-13, AC-14
    {
        var executor = new FakeExecutor
        {
            InvokeBehavior = async request => await Echo()(request) with
            {
                Logs = [new SandboxLogLine(DateTimeOffset.UtcNow, "stdout", """{"message":"half a pair \ud800"}"""), new SandboxLogLine(DateTimeOffset.UtcNow, "stdout", "next")],
            },
        };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Half a pair", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);

        using var response = await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["ok http guest 1"], await RunsAsync(owner, project));
        Assert.Equal("""{"message":"half a pair \ud800"}|next""",
            await ScalarAsync<string>(owner, "SELECT (logs->0->>'message') || '|' || (logs->1->>'message') FROM functions.runs", Cancel));
    }

    [Fact]
    public async Task A_closed_function_a_missing_one_and_an_unknown_project_answer_the_same_404_and_nothing_runs() // covers: AC-1, AC-3
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Closed", Cancel);
        await client.DeployedAsync(host, admin, project, []);

        var closed = await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel), HttpStatusCode.NotFound, "function.not_found");
        var missing = await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, project, "nope"), Cancel), HttpStatusCode.NotFound, "function.not_found");
        var otherProject = Orvano.Wire.Ids.ProjectId.New().ToString();
        var unknown = await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, otherProject, "hello"), Cancel), HttpStatusCode.NotFound, "function.not_found");
        Assert.Equal(closed.GetProperty("detail").GetString(), unknown.GetProperty("detail").GetString());
        Assert.Contains("nope", missing.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, "not-an-id", "hello"), Cancel), HttpStatusCode.BadRequest, "id.invalid");
        Assert.Empty(executor.Invocations);

        // A key with functions.write bypasses the rule; one without is refused before anything is read.
        var (_, writer) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.FunctionsWrite]);
        var (_, reader) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.DatabaseRead], name: "Reader");
        using (var ok = await client.SendAsync(Call(HttpMethod.Get, project, "hello", writer), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        Assert.Equal("api_key", executor.LastHeaders()["Orvano-Caller"]);
        Assert.StartsWith("key_", executor.LastHeaders()["Orvano-Caller-Id"], StringComparison.Ordinal);
        await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, project, "hello", reader), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");

        // Tokens Orvano would own but does not know, an agent and a CLI login.
        var bad = await client.SendAsync(Call(HttpMethod.Get, project, "hello", "ork_" + new string('a', 48)), Cancel);
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        Assert.Contains("invalid_token", bad.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
        await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, project, "hello", "orf_bad.sig"), Cancel), HttpStatusCode.Unauthorized, "auth.function_key_invalid");
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["functions.write"]);
        var agentProblem = await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, project, "hello", agent), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Contains("function.invoke", agentProblem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, project, "hello", "orl_" + new string('a', 48)), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");

        // A third party's bearer is not read: the caller is a guest and the header reaches the function.
        await client.SendAsync(Fn(HttpMethod.Patch, "/hello", admin, project, new { invoke = Guests }), Cancel);
        using (var third = await client.SendAsync(Call(HttpMethod.Get, project, "hello", "eyJhbGciOiJIUzI1NiJ9.e30.sig"), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, third.StatusCode);
        }

        Assert.Equal("guest", executor.LastHeaders()["Orvano-Caller"]);
        Assert.Equal("Bearer eyJhbGciOiJIUzI1NiJ9.e30.sig", executor.LastHeaders()["Authorization"]);
    }

    [Fact]
    public async Task A_user_reaches_a_users_function_with_its_id_labels_and_token_and_a_guest_does_not() // covers: AC-3, AC-5
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel, "Users");
        await client.DeployedAsync(host, admin, project, ["label:pro"]);
        var user = await client.SignedInUserAsync(key, project, Cancel);

        await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, project, "hello", user.AccessToken), Cancel), HttpStatusCode.NotFound, "function.not_found");
        using (var labeled = await client.UpdateUserAsync(key, project, user.UserId, new { labels = ProBeta }, Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, labeled.StatusCode);
        }

        using var answer = await client.SendAsync(Call(HttpMethod.Get, project, "hello", user.AccessToken), Cancel);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var headers = executor.LastHeaders();
        Assert.Equal("user", headers["Orvano-Caller"]);
        Assert.Equal(user.UserId, headers["Orvano-User-Id"]);
        Assert.Equal(user.UserId, headers["Orvano-Caller-Id"]);
        Assert.Equal("beta,pro", string.Join(',', headers["Orvano-User-Labels"].Split(',').Order(StringComparer.Ordinal)));
        Assert.Equal(user.AccessToken, headers["Orvano-User-Token"]);
        Assert.False(headers.ContainsKey("Authorization"));
        Assert.DoesNotContain(user.AccessToken, await answer.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);

        await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel), HttpStatusCode.NotFound, "function.not_found");
    }

    [Fact]
    public async Task Invoke_answers_the_result_runs_the_same_path_and_a_dry_run_calls_nothing() // covers: AC-9, AC-8
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Invoke", Cancel);
        await client.DeployedAsync(host, admin, project, ["guests"]);

        using var dry = Anonymous(HttpMethod.Post, "/v1/functions/hello/invoke", project, new { method = "PUT", path = "/a", body = "x" });
        dry.Headers.TryAddWithoutValidation("Orvano-Dry-Run", "true");
        var dryBody = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(JsonValueKind.Null, dryBody.GetProperty("result").GetProperty("run_id").ValueKind);
        Assert.Empty(executor.Invocations);

        using var call = Anonymous(HttpMethod.Post, "/v1/functions/hello/invoke", project,
            new { method = "PUT", path = "/a", query = "q=1", headers = new Dictionary<string, string> { ["X-One"] = "1", ["Orvano-Caller"] = "forged" }, body = "aGk=", body_encoding = "base64" });
        call.Headers.TryAddWithoutValidation("Idempotency-Key", "retry-1");
        var result = await JsonAsync(await client.SendAsync(call, Cancel), HttpStatusCode.OK, Cancel);
        var sent = Assert.Single(executor.Invocations);
        Assert.Equal("PUT", sent.Request.Method);
        Assert.Equal("hi", Encoding.UTF8.GetString(Convert.FromBase64String(sent.Request.BodyBase64!)));
        Assert.Equal("call", sent.Request.Headers!["Orvano-Trigger"]);
        Assert.Equal("guest", sent.Request.Headers["Orvano-Caller"]);
        Assert.Equal("retry-1", sent.Request.Headers["Idempotency-Key"]);
        Assert.Equal(200, result.GetProperty("status").GetInt32());
        Assert.Equal("utf8", result.GetProperty("body_encoding").GetString());
        Assert.Equal("[redacted]", result.GetProperty("headers").GetProperty("X-Echo").GetString());
        Assert.False(result.GetProperty("headers").TryGetProperty("Set-Cookie", out _));
        Assert.Equal(sent.Request.Headers["Orvano-Run"], result.GetProperty("run_id").GetString());

        await ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/functions/hello/invoke", project, new { headers = new Dictionary<string, string> { ["Bad Name"] = "x" } }), Cancel),
            HttpStatusCode.BadRequest, "function_call.invalid_request");
        await ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/functions/hello/invoke", project, new { body = "!!", body_encoding = "base64" }), Cancel),
            HttpStatusCode.BadRequest, "function_call.invalid_request");

        // AC-8: the function's own key calls another function one level deeper, with the parent recorded.
        var functionKey = sent.Request.Headers["Orvano-Key"];
        using (var nested = WithKey(HttpMethod.Post, "/v1/functions/hello/invoke", functionKey, project, new { }))
        {
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(nested, Cancel)).StatusCode);
        }

        Assert.Equal("function", executor.LastHeaders()["Orvano-Caller"]);
        Assert.Equal(["ok call function 2", "ok call guest 1"], await RunsAsync(owner, project));
        var parent = await TenancyTestHelpers.ScalarAsync<Guid>(owner, "SELECT parent_run_id FROM functions.runs WHERE depth = 2", Cancel);
        Assert.Equal(Orvano.Wire.Ids.RunId.Parse(sent.Request.Headers["Orvano-Run"], null).Value, parent);

        // A function key is refused on management endpoints and in another project.
        await ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/functions", functionKey, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, other, "hello", functionKey), Cancel), HttpStatusCode.Forbidden, "project.mismatch");
    }

    [Theory]
    [InlineData(SandboxOutcome.Timeout, HttpStatusCode.GatewayTimeout, "function_call.timeout")]
    [InlineData(SandboxOutcome.OutOfMemory, HttpStatusCode.BadGateway, "function_call.out_of_memory")]
    [InlineData(SandboxOutcome.Crashed, HttpStatusCode.BadGateway, "function_call.crashed")]
    public async Task An_outcome_other_than_ok_answers_its_problem_with_the_run(SandboxOutcome outcome, HttpStatusCode status, string code) // covers: AC-10, AC-11
    {
        var executor = new FakeExecutor
        {
            InvokeBehavior = _ => Task.FromResult(new SandboxInvocationResult(outcome, null, null, null, 5000, false, "sbx_fake",
                [new SandboxLogLine(DateTimeOffset.UtcNow, "stdout", "before the end")], 0, true)),
        };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Failing", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);

        using var response = await client.SendAsync(Call(HttpMethod.Post, project, "hello"), Cancel);
        await ProblemAsync(response, status, code);
        var run = response.Headers.GetValues("Orvano-Run").Single();
        var detail = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello/runs/" + run, admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("before the end", detail.GetProperty("logs")[0].GetProperty("message").GetString());
        Assert.Single(await RunsAsync(owner, project));
    }

    [Fact]
    public async Task Busy_unavailable_not_deployed_and_a_bad_status_answer_their_problems() // covers: AC-10, AC-6
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Problems", Cancel);
        await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "", admin, project, new { name = "idle", runtime = "node22", invoke = AnyCaller }), Cancel),
            HttpStatusCode.Created, Cancel);
        await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, project, "idle"), Cancel), HttpStatusCode.ServiceUnavailable, "function_call.not_deployed");

        await client.DeployedAsync(host, admin, project, ["any"]);
        executor.InvokeBehavior = _ => throw new Orvano.Infrastructure.Executor.ExecutorProblemException(new Orvano.Wire.Errors.Problem(
            "https://orvano.dev/errors/sandbox.busy", "Executor busy", 503, "sandbox.busy", "busy", "", "", Orvano.Wire.Ids.RequestId.New(), null));
        var busy = await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel);
        await ProblemAsync(busy, HttpStatusCode.ServiceUnavailable, "function_call.busy");
        Assert.Equal("1", busy.Headers.GetValues("Retry-After").Single());

        executor.InvokeBehavior = _ => Task.FromResult(new SandboxInvocationResult(SandboxOutcome.Ok, 99, null, null, 3, false, "sbx_fake"));
        await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel), HttpStatusCode.BadGateway, "function_call.bad_answer");
        Assert.Equal(["bad_answer http guest 1", "busy http guest 1"], await RunsAsync(owner, project));
    }

    [Fact]
    public async Task Caps_refuse_a_long_path_a_large_body_and_too_many_headers_before_any_call() // covers: AC-2
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string> { ["Functions:Calls:MaxBodyBytes"] = "1024" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Caps", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);

        await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, project, "hello/" + new string('a', 1100)), Cancel), HttpStatusCode.RequestUriTooLong, "function_call.uri_too_long");
        await ProblemAsync(await client.SendAsync(Call(HttpMethod.Post, project, "hello", body: new string('b', 1025)), Cancel), HttpStatusCode.RequestEntityTooLarge,
            "function_call.body_too_large");
        using var many = Call(HttpMethod.Get, project, "hello");
        for (var i = 0; i < 70; i++)
        {
            many.Headers.TryAddWithoutValidation($"X-H{i}", "v");
        }

        await ProblemAsync(await client.SendAsync(many, Cancel), HttpStatusCode.RequestHeaderFieldsTooLarge, "function_call.headers_too_large");

        // Before the function is looked up, like the other caps.
        using var nowhere = Call(HttpMethod.Get, project, "missing");
        for (var i = 0; i < 70; i++)
        {
            nowhere.Headers.TryAddWithoutValidation($"X-H{i}", "v");
        }

        await ProblemAsync(await client.SendAsync(nowhere, Cancel), HttpStatusCode.RequestHeaderFieldsTooLarge, "function_call.headers_too_large");
        Assert.Empty(executor.Invocations);
    }

    [Fact]
    public async Task A_preflight_is_answered_for_a_registered_origin_only_and_an_answer_carries_cors() // covers: AC-21
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Cors", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        await client.CreatePlatformAsync(admin, project, "web", "https://app.example.com", Cancel);

        HttpRequestMessage Preflight(string origin)
        {
            var request = Call(HttpMethod.Options, project, "hello");
            request.Headers.TryAddWithoutValidation("Origin", origin);
            request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
            request.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", "content-type, x-one");
            return request;
        }

        using var allowed = await client.SendAsync(Preflight("https://app.example.com"), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, allowed.StatusCode);
        Assert.Equal("https://app.example.com", allowed.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal("600", allowed.Headers.GetValues("Access-Control-Max-Age").Single());
        using var refused = await client.SendAsync(Preflight("https://evil.example.com"), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, refused.StatusCode);
        Assert.False(refused.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.Empty(executor.Invocations);

        using var actual = Call(HttpMethod.Get, project, "hello");
        actual.Headers.TryAddWithoutValidation("Origin", "https://app.example.com");
        using var answer = await client.SendAsync(actual, Cancel);
        Assert.Equal("https://app.example.com", answer.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal("*", answer.Headers.GetValues("Access-Control-Expose-Headers").Single());
    }

    [Fact]
    public async Task A_refusal_carries_cors_for_a_registered_origin_and_every_answer_varies_by_origin() // covers: AC-21
    {
        const string App = "https://app.example.com";
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Refusals", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        await client.CreatePlatformAsync(admin, project, "web", App, Cancel);

        async Task AnswersAsync(HttpStatusCode status, string? origin, string path = "hello", string? bearer = null)
        {
            using var request = Call(HttpMethod.Get, project, path);
            if (origin is not null)
            {
                request.Headers.TryAddWithoutValidation("Origin", origin);
            }

            if (bearer is not null)
            {
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
            }

            using var answer = await client.SendAsync(request, Cancel);
            Assert.Equal(status, answer.StatusCode);
            Assert.Equal("Origin", Assert.Single(answer.Headers.Vary));
            string[] allowed = origin == App ? [App] : [];
            Assert.Equal(allowed, answer.Headers.TryGetValues("Access-Control-Allow-Origin", out var values) ? values : []);
            Assert.Equal(origin == App, answer.Headers.Contains("Access-Control-Expose-Headers"));
        }

        await AnswersAsync(HttpStatusCode.NotFound, App, "missing");
        await AnswersAsync(HttpStatusCode.Unauthorized, App, bearer: "ork_not_one_of_ours");
        await AnswersAsync(HttpStatusCode.NotFound, "https://evil.example.com", "missing");
        await AnswersAsync(HttpStatusCode.OK, App);
        await AnswersAsync(HttpStatusCode.OK, "https://evil.example.com");
        await AnswersAsync(HttpStatusCode.OK, null);
    }

    [Fact]
    public async Task A_range_answer_keeps_its_range() // covers: AC-6
    {
        var executor = new FakeExecutor
        {
            InvokeBehavior = _ => Task.FromResult(new SandboxInvocationResult(SandboxOutcome.Ok, 206,
                new Dictionary<string, string> { ["Content-Range"] = "bytes 0-4/10", ["Accept-Ranges"] = "bytes" }, Convert.ToBase64String("hello"u8), 3, false, "sbx_fake")),
        };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Ranges", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);

        using var part = await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal("bytes 0-4/10", part.Content.Headers.ContentRange?.ToString());
        Assert.Equal("bytes", Assert.Single(part.Headers.AcceptRanges));
    }

    [Fact]
    public async Task A_205_from_a_function_loses_its_body() // covers: AC-6
    {
        var executor = new FakeExecutor
        {
            InvokeBehavior = _ => Task.FromResult(new SandboxInvocationResult(SandboxOutcome.Ok, 205, null, Convert.ToBase64String("hello"u8), 3, false, "sbx_fake")),
        };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Reset", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);

        using var reset = await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel);
        Assert.Equal(HttpStatusCode.ResetContent, reset.StatusCode);
        Assert.Empty(await reset.Content.ReadAsByteArrayAsync(Cancel));
    }

    [Fact]
    public async Task An_agent_without_admin_may_narrow_who_calls_but_may_not_open_or_deploy() // covers: AC-1
    {
        var executor = new FakeExecutor();
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Agents", Cancel);
        await client.DeployedAsync(host, admin, project, ["users"]);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["functions.write"]);

        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/functions", agent, project, new { name = "open", runtime = "node22", invoke = AnyCaller }), Cancel),
            HttpStatusCode.Forbidden, "agent.approval_required");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, "/v1/functions/hello", agent, project, new { invoke = UsersGuests }), Cancel),
            HttpStatusCode.Forbidden, "agent.approval_required");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/functions/hello/deploy", agent, project,
            new { files = new[] { new { path = "index.js", content = "x" } } }), Cancel), HttpStatusCode.Forbidden, "agent.approval_required");
        var narrowed = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, "/v1/functions/hello", agent, project, new { invoke = Array.Empty<string>() }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Empty(narrowed.GetProperty("invoke").EnumerateArray());
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/functions", agent, project, new { name = "shut", runtime = "node22" }), Cancel),
            HttpStatusCode.Created, Cancel);
    }

    [Fact]
    public async Task A_member_calls_a_closed_function_through_the_twin_as_account() // covers: AC-9 (build note: function.test_invoke)
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo(202) };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Twin", Cancel);
        await client.DeployedAsync(host, admin, project, []);

        var result = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/test_invoke", admin, project,
            new { method = "GET", path = "/ping", headers = new Dictionary<string, string> { ["X-One"] = "1" } }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(202, result.GetProperty("status").GetInt32());
        var headers = executor.LastHeaders();
        Assert.Equal("account", headers["Orvano-Caller"]);
        Assert.StartsWith("acc_", headers["Orvano-Caller-Id"], StringComparison.Ordinal);
        Assert.Equal("call", headers["Orvano-Trigger"]);
        Assert.False(headers.ContainsKey("Orvano-User-Id"));
        Assert.Equal(["ok call account 1"], await RunsAsync(owner, project));

        // The client operation still keeps the closed function from a guest.
        using var guest = Anonymous(HttpMethod.Post, "/v1/functions/hello/invoke", project, new { });
        await ProblemAsync(await client.SendAsync(guest, Cancel), HttpStatusCode.NotFound, "function.not_found");
    }

    [Fact]
    public async Task The_trim_drops_old_runs_and_keeps_the_newest_per_function() // covers: AC-15
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string> { ["Functions:RunHistory:MaxPerFunction"] = "100" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Trim", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        (await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel)).Dispose();
        var superuser = postgres.SuperuserFor(owner);

        // 120 copies of the one run, a minute apart, and one older than the retention.
        await ExecuteAsync(superuser, """
            INSERT INTO functions.runs (id, project_id, function_id, deployment_id, trigger, caller_type, method, depth, request_id, outcome, status, duration_ms,
                                        cold_start, started_at, logs, logs_dropped, logs_complete)
            SELECT gen_random_uuid(), project_id, function_id, deployment_id, trigger, caller_type, method, depth, request_id, outcome, status, duration_ms,
                   cold_start, now() - make_interval(mins => g), '[]', 0, true
            FROM functions.runs, generate_series(1, 120) g
            """, Cancel);
        await ExecuteAsync(superuser, "UPDATE functions.runs SET started_at = now() - interval '8 days' WHERE started_at = (SELECT min(started_at) FROM functions.runs)", Cancel);
        await ExecuteAsync(superuser, "INSERT INTO core.jobs (id, kind, payload, state, run_at, attempts, created_at) VALUES (gen_random_uuid(), 'functions.trim_runs', '{}', 'queued', now() - interval '1 second', 0, now())", Cancel);
        await host.RunBuildsAsync();

        Assert.Equal(100, await ScalarAsync<long>(superuser, "SELECT count(*) FROM functions.runs", Cancel));
        Assert.Equal(0, await ScalarAsync<long>(superuser, "SELECT count(*) FROM functions.runs WHERE started_at < now() - interval '7 days'", Cancel));
        Assert.Equal(1, await ScalarAsync<long>(superuser, "SELECT count(*) FROM functions.runs WHERE started_at > now() - interval '1 minute'", Cancel));
    }

    [Fact]
    public async Task The_secret_read_cost_with_50_secrets_is_measured() // covers: AC-18 (the median goes into verify.md)
    {
        var durations = new System.Collections.Concurrent.ConcurrentBag<double>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "orvano.functions.invocation.prepare.duration")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, value, _, _) => durations.Add(value));
        listener.Start();

        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Cost", Cancel);
        for (var i = 0; i < 50; i++)
        {
            using var set = await client.SendAsync(InProject(HttpMethod.Post, "/v1/secrets", admin, project, new { name = $"S_{i}", value = new string('v', 200) + i }), Cancel);
            Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        }

        await client.DeployedAsync(host, admin, project, ["any"]);
        durations.Clear();
        for (var i = 0; i < 40; i++)
        {
            (await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel)).Dispose();
        }

        Assert.Equal(50, executor.Invocations.Last().Env!.Keys.Count(k => k.StartsWith("S_", StringComparison.Ordinal)));
        var sorted = durations.OrderBy(d => d).ToArray();
        Assert.True(sorted.Length >= 40, $"{sorted.Length} measurements");
        TestContext.Current.TestOutputHelper?.WriteLine($"prepare median {sorted[sorted.Length / 2]:F2} ms over {sorted.Length} calls with 50 secrets");
    }
}
