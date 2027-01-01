using System.Text.Json.Nodes;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano link</c> and how a project is chosen (AC-14).</summary>
public sealed class LinkTests : IDisposable
{
    private const string Second = "prj_01jf0000000000000000000002";

    private readonly TestCli _cli = new();

    public LinkTests() => _cli.SignIn();

    public void Dispose() => _cli.Dispose();

    private string LinkPath => Path.Combine(_cli.Work, ".orvano", "link.json");

    [Fact]
    public async Task Link_by_name_writes_the_link_file_and_its_gitignore()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200", 200, Answers.Projects((TestCli.ProjectId, "blog"), (Second, "shop")));

        Assert.Equal(0, await _cli.RunAsync("link", "--project", "shop", "--json"));

        var link = JsonNode.Parse(File.ReadAllText(LinkPath))!;
        Assert.Equal(1, link["version"]!.GetValue<int>());
        Assert.Equal(TestCli.Url, link["url"]!.GetValue<string>());
        Assert.Equal(Second, link["project_id"]!.GetValue<string>());
        Assert.Equal("shop", link["project_name"]!.GetValue<string>());
        Assert.Equal("*", File.ReadAllText(Path.Combine(_cli.Work, ".orvano", ".gitignore")).Trim());
        Assert.Equal(Second, _cli.OutJson["project"]!["id"]!.GetValue<string>());
        Assert.Equal(LinkPath, _cli.OutJson["path"]!.GetValue<string>());
    }

    [Fact]
    public async Task Link_reads_every_page_of_projects()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200", 200, """{"data":[{"id":"prj_01jf0000000000000000000000","name":"blog"}],"next_cursor":"c 1"}""");
        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200&cursor=c%201", 200, Answers.Projects((Second, "shop")));

        Assert.Equal(0, await _cli.RunAsync("link", "--project", Second, "--json"));

        Assert.Equal("shop", _cli.OutJson["project"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Link_picks_from_a_list_when_interactive()
    {
        _cli.Terminal = true;
        _cli.Input = "2\n";
        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200", 200, Answers.Projects((TestCli.ProjectId, "blog"), (Second, "shop")));

        Assert.Equal(0, await _cli.RunAsync("link"));

        Assert.Contains("2. shop (prj_01jf0000000000000000000002)", _cli.Error, StringComparison.Ordinal);
        Assert.Equal(Second, JsonNode.Parse(File.ReadAllText(LinkPath))!["project_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Link_without_a_project_and_nobody_to_ask_exits_2()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200", 200, Answers.Projects((TestCli.ProjectId, "blog")));

        Assert.Equal(2, await _cli.RunAsync("link", "--json"));

        Assert.Equal("cli.input_required", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.False(File.Exists(LinkPath));
    }

    [Theory]
    [InlineData("nope", 5, "cli.project_not_found")]
    [InlineData("prj_01jf0000000000000000000009", 5, "cli.project_not_found")]
    [InlineData("twin", 2, "cli.project_ambiguous")]
    [InlineData("Blog", 5, "cli.project_not_found")]
    public async Task Link_refuses_no_match_and_several(string project, int exit, string code)
    {
        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200", 200, Answers.Projects((TestCli.ProjectId, "blog"), (Second, "twin"), ("prj_01jf0000000000000000000003", "twin")));

        Assert.Equal(exit, await _cli.RunAsync("link", "--project", project, "--json"));

        Assert.Equal(code, _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.False(File.Exists(LinkPath));
    }

    [Fact]
    public async Task Link_dry_run_writes_nothing()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200", 200, Answers.Projects((TestCli.ProjectId, "blog")));

        Assert.Equal(0, await _cli.RunAsync("link", "--project", "blog", "--dry-run", "--json"));

        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.False(File.Exists(LinkPath));
    }

    [Fact]
    public async Task The_project_root_is_found_upwards_from_a_subfolder()
    {
        _cli.Link();
        Directory.CreateDirectory(Path.Combine(_cli.Work, "src", "deep"));
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/migrations?status=applied&limit=200", 200, Answers.Page());
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/schema", 200, """{"version":4,"tables":[]}""");

        using var nested = new NestedCli(_cli, Path.Combine(_cli.Work, "src", "deep"));
        Assert.Equal(0, await nested.RunAsync("db", "migrate", "status", "--json"));

        Assert.Equal(TestCli.ProjectId, _cli.Api.Requests[0].Header("Orvano-Project"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"data":null,"next_cursor":null}""")]
    [InlineData("""{"data":[{"name":"blog"}],"next_cursor":null}""")]
    public async Task An_answer_without_what_the_cli_reads_is_unexpected(string answer)
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200", 200, answer);

        Assert.Equal(1, await _cli.RunAsync("link", "--project", "blog", "--json"));

        Assert.Equal("cli.unexpected", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_link_nobody_may_read_stops_the_run_and_is_named()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        _cli.SignIn();
        _cli.Link();
        _cli.Env["ORVANO_PROJECT"] = "prj_01jf9999999999999999999999";
        var folder = Path.Combine(_cli.Work, ".orvano");
        File.SetUnixFileMode(folder, UnixFileMode.None);
        try
        {
            Assert.Equal(1, await _cli.RunAsync("keys", "list", "--json"));
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Equal("cli.config_invalid", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains(Path.Combine(".orvano", "link.json"), _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task A_project_command_without_a_project_exits_2_not_linked()
    {
        Assert.Equal(2, await _cli.RunAsync("db", "migrate", "status", "--json"));

        Assert.Equal("cli.not_linked", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task Project_comes_from_the_flag_then_the_variable_then_the_link_file()
    {
        _cli.Link();
        _cli.Env["ORVANO_PROJECT"] = Second;
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/migrations?status=applied&limit=200", 200, Answers.Page());
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/schema", 200, """{"version":4}""");

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "status", "--json"));
        Assert.Equal(Second, _cli.Api.Requests[^1].Header("Orvano-Project"));

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "status", "--project", "prj_01jf0000000000000000000007", "--json"));
        Assert.Equal("prj_01jf0000000000000000000007", _cli.Api.Requests[^1].Header("Orvano-Project"));
    }

    [Fact]
    public async Task An_unknown_project_id_becomes_cli_project_not_found()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/migrations?status=applied&limit=200", _ => Problem(404, "project.not_found"));

        Assert.Equal(5, await _cli.RunAsync("db", "migrate", "status", "--project", Second, "--json"));

        Assert.Equal("cli.project_not_found", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal("req_test", _cli.ErrorJson["error"]!["request_id"]!.GetValue<string>());
    }

    /// <summary>The same test CLI, run from another working folder.</summary>
    private sealed class NestedCli(TestCli cli, string folder) : IDisposable
    {
        public async Task<int> RunAsync(params string[] args)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var host = cli.Host(output, error);
            var nested = new Core.CliHost
            {
                Out = host.Out,
                Error = host.Error,
                In = host.In,
                InputIsTerminal = host.InputIsTerminal,
                GetEnvironment = host.GetEnvironment,
                WorkingDirectory = folder,
                HomeDirectory = host.HomeDirectory,
                MachineName = host.MachineName,
                Time = host.Time,
                Delay = host.Delay,
                Handler = host.Handler,
                OpenBrowser = host.OpenBrowser,
                Jitter = host.Jitter,
                NewIdempotencyKey = host.NewIdempotencyKey,
            };
            return await Cli.RunAsync(args, nested, TestContext.Current.CancellationToken, handleCtrlC: false);
        }

        public void Dispose()
        {
        }
    }
}
