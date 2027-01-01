using System.Net;
using System.Text;
using System.Text.Json;
using Npgsql;
using Orvano.Infrastructure.Executor;
using Orvano.Modules.Functions.Invocations;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0060: project secrets, the invoker's refusals, and the scan that no secret value leaves the function's environment.</summary>
public sealed class FunctionSecretApiTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static HttpRequestMessage Secret(HttpMethod method, string path, TestSession session, string project, object? json = null) =>
        InProject(method, "/v1/secrets" + path, session, project, json);

    private static async Task<JsonElement> SetAsync(HttpClient client, TestSession session, string project, string name, string value) =>
        await JsonAsync(await client.SendAsync(Secret(HttpMethod.Post, "", session, project, new { name, value }), Cancel), HttpStatusCode.OK, Cancel);

    private static async Task<string?> CodeAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync(Cancel);
        Assert.True(response.StatusCode == status, $"{(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("code").GetString();
    }

    private static async Task<string> DeployAsync(OrvanoAppFactory host, HttpClient client, TestSession admin, string project)
    {
        await client.CreateFunctionAsync(admin, project);
        var queued = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/builds?deploy=true", admin, project, content: SourceForm(NodeSource())), Cancel),
            HttpStatusCode.Created, Cancel);
        await host.RunBuildsAsync();
        return queued.GetProperty("id").GetString()!;
    }

    // covers: AC-7
    [Fact]
    public async Task A_secret_may_be_white_space_but_never_empty()
    {
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Blank", Cancel);

        await SetAsync(client, admin, project, "SEPARATOR", "\n");
        await SetAsync(client, admin, project, "SPACE", " ");
        Assert.Equal("request.validation_failed",
            await CodeAsync(await client.SendAsync(Secret(HttpMethod.Post, "", admin, project, new { name = "EMPTY", value = "" }), Cancel), HttpStatusCode.BadRequest));
    }

    // covers: AC-7, AC-8, AC-12
    [Fact]
    public async Task A_secret_is_set_updated_listed_without_its_value_and_unset_and_its_event_and_audit_name_only_the_name()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Secrets", Cancel);
        const string First = "sk_test_first_value";
        const string Second = "sk_test_second_value";

        var created = await SetAsync(client, admin, project, "STRIPE_KEY", First);
        Assert.Equal("STRIPE_KEY", created.GetProperty("name").GetString());
        Assert.DoesNotContain(First, created.GetRawText(), StringComparison.Ordinal);
        await SetAsync(client, admin, project, "STRIPE_KEY", Second);
        await SetAsync(client, admin, project, "a_lower", "x");

        var list = await JsonAsync(await client.SendAsync(Secret(HttpMethod.Get, "", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["STRIPE_KEY", "a_lower"], list.GetProperty("data").EnumerateArray().Select(s => s.GetProperty("name").GetString()));
        Assert.DoesNotContain(Second, list.GetRawText(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Secret(HttpMethod.Delete, "/a_lower", admin, project), Cancel)).StatusCode);
        Assert.Equal("secret.not_found", await CodeAsync(await client.SendAsync(Secret(HttpMethod.Delete, "/a_lower", admin, project), Cancel), HttpStatusCode.NotFound));

        Assert.Equal(["secret.created", "secret.updated", "secret.created", "secret.deleted"],
            (await FunctionOutboxAsync(owner, project)).Where(e => e.StartsWith("secret.", StringComparison.Ordinal)));
        var superuser = postgres.SuperuserFor(owner);
        var diffs = await ScalarAsync<string>(superuser, "SELECT string_agg(diff::text, ' ') FROM core.audit_events WHERE action LIKE 'secret.%'", Cancel);
        Assert.Contains("STRIPE_KEY", diffs, StringComparison.Ordinal);
        Assert.DoesNotContain("sk_test", diffs, StringComparison.Ordinal);
        var stored = await ScalarAsync<byte[]>(superuser, "SELECT value FROM functions.secrets WHERE name = 'STRIPE_KEY'", Cancel);
        Assert.DoesNotContain(Second, Encoding.UTF8.GetString(stored!), StringComparison.Ordinal);
    }

    // covers: AC-7
    [Fact]
    public async Task Names_values_and_the_caps_are_checked_before_anything_is_stored()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor(), new Dictionary<string, string> { ["Functions:Secrets:MaxPerProject"] = "3" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Rules", Cancel);

        foreach (var name in new[] { "PATH", "port", "ORVANO_ANYTHING", "orvano_lower", "ORVANO_SANDBOX_X" })
        {
            Assert.Equal("secret.name_reserved", await CodeAsync(await client.SendAsync(Secret(HttpMethod.Post, "", admin, project, new { name, value = "v" }), Cancel),
                HttpStatusCode.UnprocessableEntity));
        }

        foreach (var (name, value) in new[] { ("1BAD", "v"), ("has-dash", "v"), (new string('A', 129), "v"), ("EMPTY", ""), ("NUL", "a\0b"), ("BIG", new string('v', 32_769)) })
        {
            using var refused = await client.SendAsync(Secret(HttpMethod.Post, "", admin, project, new { name, value }), Cancel);
            var body = await refused.Content.ReadAsStringAsync(Cancel);
            Assert.Equal("request.validation_failed", await CodeAsync(refused, HttpStatusCode.BadRequest));
            Assert.DoesNotContain("a\\u0000b", body, StringComparison.Ordinal);
        }

        // The total cap: two values of 32 KiB do not fit in 48 KiB.
        await SetAsync(client, admin, project, "BIG_ONE", new string('v', 32_768));
        Assert.Equal("secret.limit_reached", await CodeAsync(await client.SendAsync(Secret(HttpMethod.Post, "", admin, project,
            new { name = "BIG_TWO", value = new string('v', 32_768) }), Cancel), HttpStatusCode.Conflict));
        // An update replaces its own bytes, so it fits.
        await SetAsync(client, admin, project, "BIG_ONE", new string('w', 32_768));
        await SetAsync(client, admin, project, "TWO", "2");
        await SetAsync(client, admin, project, "THREE", "3");
        Assert.Equal("secret.limit_reached", await CodeAsync(await client.SendAsync(Secret(HttpMethod.Post, "", admin, project, new { name = "FOUR", value = "4" }), Cancel),
            HttpStatusCode.Conflict));
        await SetAsync(client, admin, project, "TWO", "two");
        Assert.Equal(3L, await ScalarAsync<long>(postgres.SuperuserFor(owner), "SELECT count(*) FROM functions.secrets", Cancel));
    }

    // covers: AC-13
    [Fact]
    public async Task Viewers_list_agents_set_but_never_unset_and_projects_stay_apart()
    {
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Access", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        await SetAsync(client, admin, project, "KEY", "v");
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Secret(HttpMethod.Get, "", viewer, project), Cancel)).StatusCode);
        await ProblemAsync(await client.SendAsync(Secret(HttpMethod.Post, "", viewer, project, new { name = "MINE", value = "v" }), Cancel), HttpStatusCode.Forbidden,
            "auth.role_required");
        await ProblemAsync(await client.SendAsync(Secret(HttpMethod.Delete, "/KEY", viewer, project), Cancel), HttpStatusCode.Forbidden, "auth.role_required");

        var otherList = await JsonAsync(await client.SendAsync(Secret(HttpMethod.Get, "", admin, other), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Empty(otherList.GetProperty("data").EnumerateArray());
        await ProblemAsync(await client.SendAsync(Secret(HttpMethod.Delete, "/KEY", admin, other), Cancel), HttpStatusCode.NotFound, "secret.not_found");

        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["functions.read", "functions.write"]);
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/secrets", token, json: new { name = "AGENT", value = "v" }), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/secrets", token), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(AsAgent(HttpMethod.Delete, "/v1/secrets/AGENT", token), Cancel)).StatusCode);
        var (_, readOnly) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["functions.read"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/secrets", readOnly, json: new { name = "NO", value = "v" }), Cancel)).StatusCode);
    }

    // covers: AC-8, AC-10
    [Fact]
    public async Task The_invoker_refuses_without_a_function_a_deployment_or_every_secret_and_maps_executor_failures()
    {
        var measured = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "orvano.functions.invocations")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.Start();

        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Invoke", Cancel);
        const string Planted = "planted-executor-detail";

        Assert.Equal(FunctionInvokeFailure.NotFound, (await host.InvokeAsync(project, "hello")).Failure);
        await client.CreateFunctionAsync(admin, project);
        Assert.Equal(FunctionInvokeFailure.NotDeployed, (await host.InvokeAsync(project, "hello")).Failure);
        await client.SendAsync(Fn(HttpMethod.Post, "/hello/builds?deploy=true", admin, project, content: SourceForm(NodeSource())), Cancel);
        await host.RunBuildsAsync();

        foreach (var (thrown, expected) in new (Exception Thrown, FunctionInvokeFailure Expected)[]
        {
            (new ExecutorProblemException(ExecutorProblem("sandbox.busy", Planted)), FunctionInvokeFailure.Busy),
            (new ExecutorProblemException(ExecutorProblem("sandbox.runtime_unavailable", Planted)), FunctionInvokeFailure.ExecutorUnavailable),
            (new ExecutorUnavailableException(Planted), FunctionInvokeFailure.ExecutorUnavailable),
            (new InvalidOperationException(Planted), FunctionInvokeFailure.Internal),
        })
        {
            executor.InvokeBehavior = _ => throw thrown;
            Assert.Equal(expected, (await host.InvokeAsync(project, "hello")).Failure);
        }

        executor.InvokeBehavior = _ => Task.FromResult(new SandboxInvocationResult(SandboxOutcome.Timeout, null, null, null, 15_000, false, "sbx_fake"));
        var timedOut = await host.InvokeAsync(project, "hello");
        Assert.Null(timedOut.Failure);
        Assert.Equal(SandboxOutcome.Timeout, timedOut.Result!.Outcome);
        Assert.DoesNotContain(Planted, host.Logs.AllText, StringComparison.Ordinal);

        // A sealed value moved under another name no longer opens: the call is refused and nothing is sent.
        await SetAsync(client, admin, project, "ONE", "one");
        await SetAsync(client, admin, project, "TWO", "two");
        await ExecuteAsync(postgres.SuperuserFor(owner), "UPDATE functions.secrets SET value = (SELECT value FROM functions.secrets WHERE name = 'ONE') WHERE name = 'TWO'", Cancel);
        var sent = executor.Invocations.Count;
        Assert.Equal(FunctionInvokeFailure.SecretsUnavailable, (await host.InvokeAsync(project, "hello")).Failure);
        Assert.Equal(sent, executor.Invocations.Count);

        // A listener hears every host in the process: assert the measurements were made, never a count.
        foreach (var reason in new[] { "not_found", "not_deployed", "busy", "executor_unavailable", "internal", "secrets_unavailable" })
        {
            Assert.Contains($"orvano.functions.invocations outcome=refused reason={reason}", measured);
        }

        Assert.Contains("orvano.functions.invocations outcome=timeout", measured);
    }

    private static Problem ExecutorProblem(string code, string detail) =>
        new("about:blank", "Problem", 503, code, detail, "hint", "/docs", RequestId.New(), null);

    // covers: AC-8, AC-9, AC-16
    [Fact]
    public async Task No_secret_value_reaches_a_log_event_audit_row_build_response_or_other_table()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Leak", Cancel);
        var viaApi = "planted-api-" + Guid.NewGuid().ToString("N");
        var viaMcp = "planted-mcp-" + Guid.NewGuid().ToString("N");
        var viaUpdate = "planted-update-" + Guid.NewGuid().ToString("N");
        var requestBody = "planted-body-" + Guid.NewGuid().ToString("N");
        var viaIdempotent = "planted-idem-" + Guid.NewGuid().ToString("N");

        var responses = new StringBuilder();
        responses.Append((await SetAsync(client, admin, project, "API_KEY", viaApi)).GetRawText());
        responses.Append((await SetAsync(client, admin, project, "API_KEY", viaUpdate)).GetRawText());
        using (var dry = Secret(HttpMethod.Post, "", admin, project, new { name = "DRY", value = viaApi }))
        {
            dry.Headers.Add("Orvano-Dry-Run", "true");
            using var dryAnswer = await client.SendAsync(dry, Cancel);
            responses.Append(await dryAnswer.Content.ReadAsStringAsync(Cancel));
        }

        // A set under an Idempotency-Key, sent twice: the second answer is the stored one, and the stored record (in
        // the dump below) holds the request's hash and the name only, never the value.
        var idempotencyKey = "idem-" + Guid.NewGuid().ToString("N");
        for (var send = 0; send < 2; send++)
        {
            using var keyed = Secret(HttpMethod.Post, "", admin, project, new { name = "IDEM_KEY", value = viaIdempotent });
            keyed.Headers.Add("Idempotency-Key", idempotencyKey);
            using var keyedAnswer = await client.SendAsync(keyed, Cancel);
            Assert.Equal(HttpStatusCode.OK, keyedAnswer.StatusCode);
            Assert.Equal(send == 1, keyedAnswer.Headers.TryGetValues("Idempotency-Replayed", out var replayed) && replayed.Single() == "true");
            responses.Append(await keyedAnswer.Content.ReadAsStringAsync(Cancel));
        }

        Assert.Equal(1L, await ScalarAsync<long>(postgres.SuperuserFor(owner), "SELECT count(*) FROM core.idempotency_keys WHERE key = $1", Cancel, idempotencyKey));

        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["functions.read", "functions.write"]);
        await using (var mcp = await host.McpAsync(token, Cancel))
        {
            var result = await mcp.CallToolAsync("set_secret", new Dictionary<string, object?> { ["name"] = "MCP_KEY", ["value"] = viaMcp }, cancellationToken: Cancel);
            Assert.NotEqual(true, result.IsError);
            responses.Append(result.Text());
        }

        responses.Append(await (await client.SendAsync(Secret(HttpMethod.Get, "", admin, project), Cancel)).Content.ReadAsStringAsync(Cancel));
        await DeployAsync(host, client, admin, project);
        var body = Convert.ToBase64String(Encoding.UTF8.GetBytes(requestBody));
        Assert.Null((await host.InvokeAsync(project, "hello", body)).Failure);
        var env = Assert.Single(executor.Invocations).Env!;
        Assert.Equal(viaUpdate, env["API_KEY"]);
        Assert.Equal(viaMcp, env["MCP_KEY"]);
        Assert.Equal(viaIdempotent, env["IDEM_KEY"]);
        Assert.False(env.ContainsKey("DRY"));

        // An executor problem that quotes the request and a value is logged by its code only.
        executor.InvokeBehavior = _ => throw new ExecutorProblemException(ExecutorProblem("sandbox.image_not_found", $"{viaUpdate} {requestBody}"));
        Assert.Equal(FunctionInvokeFailure.Internal, (await host.InvokeAsync(project, "hello", body)).Failure);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Secret(HttpMethod.Delete, "/API_KEY", admin, project), Cancel)).StatusCode);
        var invocations = executor.Invocations.ToArray();

        var build = Assert.Single(executor.Builds);
        var everything = string.Join('\n', responses.ToString(), host.Logs.AllText, Encoding.Latin1.GetString(build.Source), build.Spec.ToString(),
            string.Join('\n', invocations.Select(i => i.ToString())), await DumpDatabaseAsync(postgres.SuperuserFor(owner)));
        foreach (var value in new[] { viaApi, viaMcp, viaUpdate, viaIdempotent, requestBody })
        {
            Assert.DoesNotContain(value, everything, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToHexString(Encoding.UTF8.GetBytes(value)), everything, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(value)), everything, StringComparison.Ordinal);
        }
    }

    // covers: AC-15
    [Fact]
    public async Task A_deleted_project_loses_its_deployments_and_secrets()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var gone = await client.CreateProjectIdAsync(admin, "Gone", Cancel);
        var kept = await client.CreateProjectIdAsync(admin, "Kept", Cancel);
        foreach (var project in new[] { gone, kept })
        {
            await DeployAsync(host, client, admin, project);
            await SetAsync(client, admin, project, "KEY", "v");
        }

        await host.Consumers().RunConsumerOnceAsync("functions_projects", Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{gone}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("functions_projects", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        var superuser = postgres.SuperuserFor(owner);
        Assert.Equal(1L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM functions.deployments", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM functions.secrets", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM functions.builds", Cancel));
    }

    /// <summary>Every row of every table outside the system schemas, as text (bytea as hex), read as the superuser past every wall.</summary>
    private static async Task<string> DumpDatabaseAsync(string superuser)
    {
        await using var connection = new NpgsqlConnection(superuser);
        await connection.OpenAsync(Cancel);
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand("""
            SELECT quote_ident(table_schema) || '.' || quote_ident(table_name) FROM information_schema.tables
             WHERE table_type = 'BASE TABLE' AND table_schema NOT IN ('pg_catalog', 'information_schema')
            """, connection))
        await using (var reader = await list.ExecuteReaderAsync(Cancel))
        {
            while (await reader.ReadAsync(Cancel))
            {
                tables.Add(reader.GetString(0));
            }
        }

        var text = new StringBuilder();
        foreach (var table in tables)
        {
            await using var dump = new NpgsqlCommand($"SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM {table} t", connection);
            text.Append(table).Append('\n').Append(await dump.ExecuteScalarAsync(Cancel)).Append('\n');
        }

        Assert.Contains("functions.secrets", text.ToString(), StringComparison.Ordinal);
        return text.ToString();
    }
}
