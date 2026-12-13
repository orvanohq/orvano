using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano functions github show|link|unlink|deploy</c> (spec 0066, AC-15).</summary>
public sealed class GitHubTests : IDisposable
{
    private const string Path = "/v1/functions/hello/github";
    private const string AgentToken = "ora_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef";
    private const string BuildId = "bld_01jf0000000000000000000000";
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    private const string Link = $$$"""{"function":"hello","repository_id":9001,"repository":"acme/api","branch":"main","folder":"functions/hello","created_at":"2026-12-13T09:00:00Z","updated_at":"2026-12-13T09:00:00Z","last_build":{"id":"{{{BuildId}}}","status":"succeeded","git_commit":"{{{Commit}}}","created_at":"2026-12-13T10:00:00Z"}}""";

    private const string LogsPath = $"/v1/functions/hello/builds/{BuildId}/logs?after=0&limit=1000&wait=25";
    private const string Done = """{"lines":[{"seq":1,"stream":"system","text":"deployment created","at":"2026-12-13T12:00:00Z"}],"next_after":1,"done":true,"truncated":false}""";

    private static readonly string Current = $$"""
        {"id":"agt_01jf0000000000000000000000","project":{"id":"{{TestCli.ProjectId}}","name":"blog"},"name":"Claude Code","scopes":["functions.write"],
         "dry_run_only":false,"secret_hint":"cdef","status":"live","issued_by":{"id":"acc_01jf0000000000000000000000","name":"Ada"},
         "expires_at":"2026-12-14T20:00:00Z","revoked_at":null,"revoked_reason":null,"last_used_at":null,"created_at":"2026-12-13T12:00:00Z","updated_at":"2026-12-13T12:00:00Z"}
        """;

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    private static string Build(string status, string? deployment) => $$$"""
        {"id":"{{{BuildId}}}","function":"hello","runtime":"node22","base_image":"orvano/orvano-runtime-node22:0.3.0","base_image_id":null,"status":"{{{status}}}","failure":null,
         "source_bytes":120,"source_sha256":"00","log_lines":1,"log_truncated":false,"created_at":"2026-12-13T12:00:00Z","started_at":null,"finished_at":null,
         "duration_ms":null,"deploy":true,"deployment_id":{{{(deployment is null ? "null" : $"\"{deployment}\"")}}},
         "git":{"repository":"acme/api","branch":"main","commit":"{{{Commit}}}","pushed_at":"2026-12-13T11:59:00Z"}}
        """;

    private static string Deployment(string id, bool active) =>
        $$"""{"id":"{{id}}","function":"hello","build_id":"{{BuildId}}","runtime":"node22","base_image":"orvano/orvano-runtime-node22:0.3.0","active":{{(active ? "true" : "false")}},"created_at":"2026-12-13T12:01:00Z","activated_at":null}""";

    [Fact]
    public async Task Show_names_the_repository_branch_folder_and_newest_build()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, Path, 200, Link);

        Assert.Equal(0, await _cli.RunAsync("functions", "github", "show", "hello"));

        Assert.Contains("hello deploys from acme/api on main, folder functions/hello.", _cli.Out, StringComparison.Ordinal);
        Assert.Contains($"Newest build from GitHub: {BuildId} succeeded at 0123456", _cli.Out, StringComparison.Ordinal);
        Assert.Equal(TestCli.ProjectId, _cli.Api.Requests[0].Header("Orvano-Project"));

        Assert.Equal(0, await _cli.RunAsync("functions", "github", "show", "hello", "--json"));
        Assert.Equal(9001, _cli.OutJson["link"]!["repository_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task Show_of_an_unlinked_function_keeps_the_server_code()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, Path, _ => Problem(404, "function_github_link.not_found"));

        Assert.Equal(5, await _cli.RunAsync("functions", "github", "show", "hello", "--json"));
        Assert.Equal("function_github_link.not_found", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Link_sends_the_repository_branch_and_folder()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, Path, 200, Link);

        Assert.Equal(0, await _cli.RunAsync("functions", "github", "link", "hello", "--repo", "acme/api", "--branch", "main", "--folder", "functions/hello"));

        var sent = _cli.Api.To(HttpMethod.Post, Path)[0];
        Assert.Equal("""{"repository":"acme/api","branch":"main","folder":"functions/hello"}""", sent.Body);
        Assert.NotNull(sent.Header("Idempotency-Key"));
        Assert.Contains("Linked hello to acme/api on main, folder functions/hello.", _cli.Out, StringComparison.Ordinal);

        Assert.Equal(0, await _cli.RunAsync("functions", "github", "link", "hello", "--repo", "acme/api", "--branch", "main"));
        Assert.Equal("""{"repository":"acme/api","branch":"main"}""", _cli.Api.To(HttpMethod.Post, Path)[1].Body);
    }

    [Fact]
    public async Task Link_needs_the_repository_and_the_branch()
    {
        _cli.SignIn();
        _cli.Link();

        Assert.Equal(2, await _cli.RunAsync("functions", "github", "link", "hello", "--branch", "main"));
        Assert.Equal(2, await _cli.RunAsync("functions", "github", "link", "hello", "--repo", "acme/api"));
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task Link_and_unlink_dry_runs_change_nothing()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, Path, 200, Answers.DryRun(Link));
        _cli.Api.On(HttpMethod.Delete, Path, _ => Empty(204));

        Assert.Equal(0, await _cli.RunAsync("functions", "github", "link", "hello", "--repo", "acme/api", "--branch", "main", "--dry-run"));
        Assert.Contains("Dry run: the server would link hello to acme/api on main.", _cli.Out, StringComparison.Ordinal);
        Assert.Equal("true", _cli.Api.Requests[0].Header("Orvano-Dry-Run"));

        Assert.Equal(0, await _cli.RunAsync("functions", "github", "unlink", "hello", "--dry-run", "--json"));
        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.False(_cli.OutJson["unlinked"]!.GetValue<bool>());

        Assert.Equal(0, await _cli.RunAsync("functions", "github", "unlink", "hello"));
        Assert.Contains("Removed the GitHub link of hello.", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unlink_with_an_agent_token_is_refused_before_any_call()
    {
        _cli.SignIn(token: AgentToken);
        _cli.Link();

        Assert.Equal(4, await _cli.RunAsync("functions", "github", "unlink", "hello", "--json"));
        Assert.Equal("cli.agent_token_not_allowed", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task Deploy_follows_the_build_and_exits_0_when_the_deployment_is_active()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, $"{Path}/deploy", 201, Build("queued", null));
        _cli.Api.On(HttpMethod.Get, LogsPath, 200, Done);
        _cli.Api.On(HttpMethod.Get, $"/v1/functions/hello/builds/{BuildId}", 200, Build("succeeded", "dpl_01jf0000000000000000000001"));
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello/deployments/dpl_01jf0000000000000000000001", 200, Deployment("dpl_01jf0000000000000000000001", active: true));

        Assert.Equal(0, await _cli.RunAsync("functions", "github", "deploy", "hello"));

        Assert.Contains("Deployed hello from acme/api main at 0123456", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("deployment dpl_01jf0000000000000000000001 is active", _cli.Out, StringComparison.Ordinal);
        Assert.NotNull(_cli.Api.To(HttpMethod.Post, $"{Path}/deploy")[0].Header("Idempotency-Key"));
    }

    [Fact]
    public async Task Deploy_exits_1_when_its_deployment_is_not_active_and_no_wait_prints_the_build()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, $"{Path}/deploy", 201, Build("queued", null));
        _cli.Api.On(HttpMethod.Get, LogsPath, 200, Done);
        _cli.Api.On(HttpMethod.Get, $"/v1/functions/hello/builds/{BuildId}", 200, Build("succeeded", "dpl_01jf0000000000000000000001"));
        _cli.Api.On(HttpMethod.Get, "/v1/functions/hello/deployments/dpl_01jf0000000000000000000001", 200, Deployment("dpl_01jf0000000000000000000001", active: false));

        Assert.Equal(1, await _cli.RunAsync("functions", "github", "deploy", "hello", "--json"));
        Assert.Equal("cli.deploy_not_active", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());

        Assert.Equal(0, await _cli.RunAsync("functions", "github", "deploy", "hello", "--no-wait"));
        Assert.Contains(BuildId, _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deploy_with_an_agent_token_is_allowed_and_a_refusal_keeps_its_code()
    {
        _cli.SignIn(token: AgentToken);
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/agent_token", 200, Current);
        _cli.Api.On(HttpMethod.Post, $"{Path}/deploy", _ => Problem(404, "github.branch_not_found"));

        Assert.Equal(5, await _cli.RunAsync("functions", "github", "deploy", "hello", "--json"));
        Assert.Equal("github.branch_not_found", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }
}
