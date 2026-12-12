using Orvano.Cli.Commands.Functions;
using Orvano.Cli.Commands.Secrets;
using Orvano.Cli.Core;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary>
/// <c>orvano functions update|deploy|deployments|rollback</c> and <c>orvano secrets</c> (spec 0060, AC-14). No secret
/// value ever reaches the CLI's own output.
/// </summary>
public sealed class DeploymentTests : IDisposable
{
    private const string AgentToken = "ora_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef";
    private const string BuildId = "bld_01jf0000000000000000000000";
    private const string Planted = "sk_live_planted_value";
    private const string Hello = """{"id":"fnc_01jf0000000000000000000000","name":"hello","runtime":"node22","created_at":"2026-12-10T12:00:00Z","updated_at":"2026-12-10T12:00:00Z","latest_build":null,"timeout_ms":30000,"memory_mb":512,"concurrency":2,"active_deployment":null}""";
    private const string Secret = """{"name":"STRIPE_KEY","created_at":"2026-12-10T12:00:00Z","updated_at":"2026-12-10T12:00:00Z"}""";

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    private static string Build(string status, string? deployment) => $$"""
        {"id":"{{BuildId}}","function":"hello","runtime":"node22","base_image":"orvano/orvano-runtime-node22:0.3.0","base_image_id":null,"status":"{{status}}","failure":null,
         "source_bytes":120,"source_sha256":"00","log_lines":1,"log_truncated":false,"created_at":"2026-12-10T12:00:00Z","started_at":null,"finished_at":null,
         "duration_ms":null,"deploy":true,"deployment_id":{{(deployment is null ? "null" : $"\"{deployment}\"")}}}
        """;

    private static string Deployment(string id, bool active, string created) =>
        $$"""{"id":"{{id}}","function":"hello","build_id":"{{BuildId}}","runtime":"node22","base_image":"orvano/orvano-runtime-node22:0.3.0","active":{{(active ? "true" : "false")}},"created_at":"{{created}}","activated_at":null}""";

    private const string LogsPath = $"/v1/functions/hello/builds/{BuildId}/logs?after=0&limit=1000&wait=25";
    private const string Done = """{"lines":[{"seq":1,"stream":"system","text":"deployment created","at":"2026-12-10T12:00:00Z"}],"next_after":1,"done":true,"truncated":false}""";

    private void Folder()
    {
        var folder = Path.Combine(_cli.Work, "hello");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.js"), "export default () => new Response('hi');");
        File.WriteAllText(Path.Combine(folder, "package.json"), """{"name":"hello"}""");
    }

    // ---- deploy -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Deploy_uploads_with_deploy_true_follows_the_log_and_exits_0_when_the_deployment_is_active()
    {
        _cli.SignIn();
        _cli.Link();
        Folder();
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello", 200, Hello);
        _cli.Api.On(HttpMethod.Post, "/v1/functions/hello/builds?deploy=true", 201, Build("queued", null));
        _cli.Api.On(HttpMethod.Get, LogsPath, 200, Done);
        _cli.Api.On(HttpMethod.Get, $"/v1/functions/hello/builds/{BuildId}", 200, Build("succeeded", "dpl_01jf0000000000000000000001"));
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello/deployments/dpl_01jf0000000000000000000001", 200,
            Deployment("dpl_01jf0000000000000000000001", active: true, "2026-12-10T12:01:00Z"));

        Assert.Equal(0, await _cli.RunAsync("functions", "deploy", "hello"));

        Assert.Contains("deployment dpl_01jf0000000000000000000001 is active", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("orvano: deployment created", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deploy_exits_1_when_a_newer_deployment_stays_active()
    {
        _cli.SignIn();
        _cli.Link();
        Folder();
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello", 200, Hello);
        _cli.Api.On(HttpMethod.Post, "/v1/functions/hello/builds?deploy=true", 201, Build("queued", null));
        _cli.Api.On(HttpMethod.Get, LogsPath, 200, Done);
        _cli.Api.On(HttpMethod.Get, $"/v1/functions/hello/builds/{BuildId}", 200, Build("succeeded", "dpl_01jf0000000000000000000001"));
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello/deployments/dpl_01jf0000000000000000000001", 200,
            Deployment("dpl_01jf0000000000000000000001", active: false, "2026-12-10T12:01:00Z"));

        Assert.Equal(1, await _cli.RunAsync("functions", "deploy", "hello", "--json"));

        Assert.Equal("cli.deploy_not_active", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.False(_cli.OutJson["deployment"]!["active"]!.GetValue<bool>());
    }

    // ---- update, deployments and rollback -----------------------------------------------------------------------------

    [Fact]
    public async Task Update_sends_the_timeout_in_milliseconds_and_only_what_was_passed()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Patch, "/v1/functions/hello", 200, Hello);

        Assert.Equal(0, await _cli.RunAsync("functions", "update", "hello", "--timeout", "30", "--memory", "512"));

        Assert.Equal("""{"timeout_ms":30000,"memory_mb":512}""", _cli.Api.To(HttpMethod.Patch, "/v1/functions/hello")[0].Body);
        Assert.Contains("timeout 30 s, 512 MB, concurrency 2", _cli.Out, StringComparison.Ordinal);
        Assert.Equal(2, await _cli.RunAsync("functions", "update", "hello"));
    }

    [Fact]
    public async Task Rollback_activates_the_newest_deployment_made_before_the_active_one()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello/deployments?limit=200", 200, $$"""
            {"data":[{{Deployment("dpl_03", true, "2026-12-10T12:03:00Z")}},{{Deployment("dpl_02", false, "2026-12-10T12:02:00Z")}},{{Deployment("dpl_01", false, "2026-12-10T12:01:00Z")}}],"next_cursor":null}
            """);
        _cli.Api.On(HttpMethod.Post, "/v1/functions/hello/deployments/dpl_02/activate", 200, Deployment("dpl_02", true, "2026-12-10T12:02:00Z"));

        Assert.Equal(0, await _cli.RunAsync("functions", "rollback", "hello"));

        Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/functions/hello/deployments/dpl_02/activate"));
        Assert.Contains("Rolled back: hello now runs dpl_02", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rollback_with_nothing_older_or_nothing_active_exits_1_and_activates_nothing()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello/deployments?limit=200", 200,
            $$"""{"data":[{{Deployment("dpl_01", true, "2026-12-10T12:01:00Z")}}],"next_cursor":null}""");
        Assert.Equal(1, await _cli.RunAsync("functions", "rollback", "hello", "--json"));
        Assert.Equal("cli.nothing_to_roll_back", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());

        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello/deployments?limit=200", 200,
            $$"""{"data":[{{Deployment("dpl_01", false, "2026-12-10T12:01:00Z")}}],"next_cursor":null}""");
        Assert.Equal(1, await _cli.RunAsync("functions", "rollback", "hello"));
        Assert.Contains("no active deployment", _cli.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(_cli.Api.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public void The_rollback_target_breaks_a_time_tie_by_id()
    {
        var at = DateTimeOffset.Parse("2026-12-10T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        DeploymentBody Of(string id, bool active) => new(id, "hello", BuildId, "node22", "img", active, at, null);
        var active = Of("dpl_b", true);

        Assert.Equal("dpl_a", FunctionCommands.RollbackTarget([Of("dpl_c", false), active, Of("dpl_a", false)], active)!.Id);
    }

    [Fact]
    public async Task Deleting_a_deployment_or_a_secret_with_an_agent_token_is_refused_before_any_call()
    {
        _cli.SignIn(token: AgentToken);
        _cli.Link();

        Assert.Equal(4, await _cli.RunAsync("functions", "deployments", "delete", "hello", "dpl_01", "--json"));
        Assert.Equal(4, await _cli.RunAsync("secrets", "unset", "STRIPE_KEY", "--json"));
        Assert.Equal("cli.agent_token_not_allowed", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    // ---- secrets --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Secrets_set_reads_the_value_from_stdin_drops_one_newline_and_never_prints_it()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/secrets", 200, Secret);
        _cli.Input = Planted + "\n";

        Assert.Equal(0, await _cli.RunAsync("secrets", "set", "STRIPE_KEY", "--json"));

        Assert.Equal($$"""{"name":"STRIPE_KEY","value":"{{Planted}}"}""", _cli.Api.To(HttpMethod.Post, "/v1/secrets")[0].Body);
        Assert.Equal("STRIPE_KEY", _cli.OutJson["data"]![0]!["name"]!.GetValue<string>());
        Assert.DoesNotContain(Planted, _cli.Out + _cli.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(Planted, new SetSecretRequest("STRIPE_KEY", Planted).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Secrets_set_with_a_value_argument_warns_and_a_dry_run_or_refusal_never_prints_it()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/secrets", 200, Answers.DryRun(Secret));

        Assert.Equal(0, await _cli.RunAsync("secrets", "set", "STRIPE_KEY", Planted, "--dry-run", "--json"));
        Assert.Contains("shell history", _cli.Error, StringComparison.Ordinal);
        Assert.Equal("true", _cli.Api.Requests[^1].Header("Orvano-Dry-Run"));
        Assert.DoesNotContain(Planted, _cli.Out + _cli.Error, StringComparison.Ordinal);

        _cli.Api.On(HttpMethod.Post, "/v1/secrets", _ => Problem(409, "secret.limit_reached"));
        Assert.Equal(7, await _cli.RunAsync("secrets", "set", "STRIPE_KEY", Planted, "--json"));
        Assert.DoesNotContain(Planted, _cli.Out + _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Secrets_set_from_an_env_file_sets_each_line_and_names_a_bad_line_by_number_only()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/secrets", 200, Secret);
        File.WriteAllText(Path.Combine(_cli.Work, ".env"), $"# keys\n\nSTRIPE_KEY={Planted}\nDB_URL=postgres://x?a=b\n");

        Assert.Equal(0, await _cli.RunAsync("secrets", "set", "--env-file", ".env"));

        Assert.Equal([$$"""{"name":"STRIPE_KEY","value":"{{Planted}}"}""", """{"name":"DB_URL","value":"postgres://x?a=b"}"""],
            _cli.Api.To(HttpMethod.Post, "/v1/secrets").Select(r => r.Body));
        Assert.Contains("Set STRIPE_KEY, DB_URL.", _cli.Out, StringComparison.Ordinal);

        var before = _cli.Api.Requests.Count;
        File.WriteAllText(Path.Combine(_cli.Work, ".env"), $"STRIPE_KEY={Planted}\n{Planted}\n");
        Assert.Equal(6, await _cli.RunAsync("secrets", "set", "--env-file", ".env", "--json"));
        Assert.Contains("Line 2 of", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain(Planted, _cli.Out + _cli.Error, StringComparison.Ordinal);
        Assert.Equal(before, _cli.Api.Requests.Count);
    }

    [Fact]
    public async Task Secrets_list_shows_names_and_unset_deletes()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/secrets?limit=200", 200, $$"""{"data":[{{Secret}}],"next_cursor":null}""");
        _cli.Api.On(HttpMethod.Delete, "/v1/secrets/STRIPE_KEY", _ => Empty(204));

        Assert.Equal(0, await _cli.RunAsync("secrets", "list"));
        Assert.Contains("STRIPE_KEY\t2026-12-10 12:00:00Z", _cli.Out, StringComparison.Ordinal);

        Assert.Equal(0, await _cli.RunAsync("secrets", "unset", "STRIPE_KEY"));
        Assert.Contains("Deleted the secret STRIPE_KEY.", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Env_file_values_keep_everything_after_the_first_equals_sign()
    {
        var path = Path.Combine(_cli.Work, "e.env");
        Directory.CreateDirectory(_cli.Work);
        await File.WriteAllTextAsync(path, "  # c\nA=1=2\n", TestContext.Current.CancellationToken);

        var secrets = await SecretCommands.ReadEnvFileAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal("1=2", Assert.Single(secrets).Value);
    }
}
