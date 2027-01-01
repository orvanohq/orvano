using System.Text.Json.Nodes;
using Orvano.Cli.Core;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary>The rules every command shares: output (AC-7), exit codes (AC-8), interactivity (AC-9), files and the API client (AC-18).</summary>
public sealed class CoreTests : IDisposable
{
    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    [Theory]
    [InlineData(400, "dry_run.invalid", 6)]
    [InlineData(401, "auth.cli_token_invalid", 3)]
    [InlineData(403, "auth.role_required", 4)]
    [InlineData(404, "user.not_found", 5)]
    [InlineData(409, "project.busy", 7)]
    [InlineData(422, "db.migration_invalid", 6)]
    [InlineData(422, "db.confirmation_required", 8)]
    [InlineData(422, "db.migration_failed", 1)]
    [InlineData(429, "rate_limit.exceeded", 9)]
    [InlineData(500, "internal.error", 1)]
    [InlineData(503, "service.unavailable", 9)]
    public async Task Api_problems_keep_their_code_and_map_to_the_fixed_exit_code(int status, string code, int exit)
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", _ => Problem(status, code, "It went wrong.", "Fix it.", retryAfter: 60));

        Assert.Equal(exit, await _cli.RunAsync("whoami", "--json"));

        var error = _cli.ErrorJson;
        Assert.Equal(code, error["error"]!["code"]!.GetValue<string>());
        Assert.Equal(status, error["error"]!["status"]!.GetValue<int>());
        Assert.Equal("Fix it.", error["error"]!["hint"]!.GetValue<string>());
        Assert.Equal("req_test", error["error"]!["request_id"]!.GetValue<string>());
        Assert.Equal(exit, error["exit_code"]!.GetValue<int>());
        Assert.Empty(_cli.Out);
        Assert.Single(_cli.Error.Trim().Split('\n'));
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("login --bogus")]
    [InlineData("db migrate new")]
    public async Task A_parse_error_is_a_usage_error(string args)
    {
        Assert.Equal(2, await _cli.RunAsync([.. args.Split(' '), "--json"]));

        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Out);
    }

    [Theory]
    [InlineData("--json=true", true)]
    [InlineData("--json:true", true)]
    [InlineData("--json=false", false)]
    public async Task A_parse_error_follows_the_json_flag_in_every_spelling(string flag, bool json)
    {
        Assert.Equal(2, await _cli.RunAsync("logs", flag, "--nope"));

        Assert.Equal(json, _cli.Error.StartsWith('{'));
    }

    // AC-7 and AC-8: whatever goes wrong ends in one error, never in a stack trace.
    [Fact]
    public async Task An_error_nobody_expected_is_cli_internal_and_never_shows_its_message()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var host = _cli.Host(output, error);
        var run = Cli.Action(host, (_, _, _) => throw new FormatException("Bearer orl_secret"));

        Assert.Equal(1, await run(Cli.Build(host).Parse(["whoami", "--json"]), TestContext.Current.CancellationToken));

        var body = System.Text.Json.Nodes.JsonNode.Parse(error.ToString())!["error"]!;
        Assert.Equal("cli.internal", body["code"]!.GetValue<string>());
        Assert.Contains("FormatException", body["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain("orl_secret", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Text_output_has_no_escape_codes()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Answers.Session);

        Assert.Equal(0, await _cli.RunAsync("whoami"));

        Assert.DoesNotContain('\u001b', _cli.Out);
        Assert.Contains("Organization: Acme", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Project:      blog (prj_01jf0000000000000000000000)", _cli.Out, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, null, false, true)]
    [InlineData(true, "true", false, false)]
    [InlineData(true, "1", false, false)]
    [InlineData(true, "0", false, true)]
    [InlineData(true, "false", false, true)]
    [InlineData(true, null, true, false)]
    [InlineData(false, null, false, false)]
    public void Interactive_needs_a_terminal_no_ci_and_no_no_input(bool terminal, string? ci, bool noInput, bool expected)
    {
        _cli.Terminal = terminal;
        if (ci is not null)
        {
            _cli.Env["CI"] = ci;
        }

        using var output = new StringWriter();
        var parse = Cli.Build(_cli.Host(output, output)).Parse(noInput ? ["whoami", "--no-input"] : ["whoami"]);
        var context = new CliContext(_cli.Host(output, output), parse);

        Assert.Equal(expected, context.Interactive);
    }

    [Fact]
    public async Task The_credentials_file_is_owner_only_and_replaced_whole()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/setup", 200, Answers.Claimed);
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Answers.Session);

        Assert.Equal(0, await _cli.RunAsync("login", "--url", TestCli.Url, "--token", TestCli.Token));
        Assert.Equal(0, await _cli.RunAsync("login", "--url", "http://localhost:5000", "--token", TestCli.OtherToken));

        var file = _cli.Credentials!;
        Assert.Equal(1, file["version"]!.GetValue<int>());
        Assert.Equal("http://localhost:5000", file["default_url"]!.GetValue<string>());
        Assert.Equal(2, file["instances"]!.AsObject().Count);
        Assert.Equal([ConfigStore.FileName, ConfigStore.LockFileName], Directory.GetFiles(_cli.ConfigFolder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_cli.CredentialsPath));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_cli.ConfigFolder, ConfigStore.LockFileName)));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_cli.ConfigFolder));
        }
    }

    [Fact]
    public async Task Open_modes_get_a_warning_not_an_error()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        _cli.SignIn();
        File.SetUnixFileMode(_cli.CredentialsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Answers.Session);

        Assert.Equal(0, await _cli.RunAsync("whoami"));

        Assert.Contains("chmod", _cli.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{nope")]
    [InlineData("""{"version":2,"instances":{}}""")]
    [InlineData("""{"version":1,"instances":null}""")]
    [InlineData("""{"version":1,"instances":{"https://orvano.example.com":null}}""")]
    [InlineData("""{"version":1,"instances":{"https://orvano.example.com":{"saved_at":"2026-12-08T12:00:00Z"}}}""")]
    public async Task An_unreadable_credentials_file_exits_1_naming_it(string content)
    {
        Directory.CreateDirectory(_cli.ConfigFolder);
        File.WriteAllText(_cli.CredentialsPath, content);

        Assert.Equal(1, await _cli.RunAsync("whoami", "--url", TestCli.Url, "--json"));

        Assert.Equal("cli.config_invalid", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains(_cli.CredentialsPath, _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_config_folder_follows_the_variables_in_order()
    {
        using var output = new StringWriter();
        _cli.Env.Remove("ORVANO_CONFIG_DIR");
        var host = _cli.Host(output, output);
        var store = new ConfigStore(host, new Output(host, false));
        Assert.Equal(Path.Combine(_cli.Home, ".config", "orvano"), store.Folder);

        _cli.Env["XDG_CONFIG_HOME"] = "/xdg";
        host = _cli.Host(output, output);
        Assert.Equal(Path.Combine("/xdg", "orvano"), new ConfigStore(host, new Output(host, false)).Folder);

        _cli.Env["ORVANO_CONFIG_DIR"] = "/explicit";
        host = _cli.Host(output, output);
        Assert.Equal("/explicit", new ConfigStore(host, new Output(host, false)).Folder);
    }

    [Fact]
    public async Task A_get_is_retried_on_no_connection_and_5xx_then_gives_up()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", Refused, _ => Problem(502, "service.unavailable"), _ => Json(200, Answers.Session));

        Assert.Equal(0, await _cli.RunAsync("whoami"));
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], _cli.Waits);

        using var down = new TestCli();
        down.SignIn();
        down.Api.On(HttpMethod.Get, "/v1/account/session", _ => Problem(503, "service.unavailable"));
        Assert.Equal(9, await down.RunAsync("whoami"));
        Assert.Equal(3, down.Api.Requests.Count);
    }

    [Fact]
    public async Task A_429_with_a_long_retry_after_is_not_retried()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", _ => Problem(429, "rate_limit.exceeded", retryAfter: 31));

        Assert.Equal(9, await _cli.RunAsync("whoami"));

        Assert.Single(_cli.Api.Requests);
    }

    [Fact]
    public async Task A_429_with_a_short_retry_after_waits_that_long()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", _ => Problem(429, "rate_limit.exceeded", retryAfter: 4), _ => Json(200, Answers.Session));

        Assert.Equal(0, await _cli.RunAsync("whoami"));

        Assert.Equal([TimeSpan.FromSeconds(4)], _cli.Waits);
    }

    [Fact]
    public async Task An_answer_without_a_problem_body_is_unexpected_with_its_status()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", _ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { Content = new StringContent("Not here") });

        Assert.Equal(1, await _cli.RunAsync("whoami", "--json"));

        Assert.Equal("cli.unexpected", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal("HTTP 404", _cli.ErrorJson["error"]!["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_cancelled_run_exits_130()
    {
        _cli.SignIn();
        using var cancel = new CancellationTokenSource();
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", _ =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        });
        using var output = new StringWriter();
        using var error = new StringWriter();

        var code = await Cli.RunAsync(["whoami"], _cli.Host(output, error), cancel.Token, handleCtrlC: false);

        Assert.Equal(130, code);
        Assert.Contains("(cli.interrupted)", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://Orvano.Example.com/", "https://orvano.example.com")]
    [InlineData("https://orvano.example.com:443", "https://orvano.example.com")]
    [InlineData("https://orvano.example.com:8443", "https://orvano.example.com:8443")]
    [InlineData("http://localhost:5000", "http://localhost:5000")]
    [InlineData("http://app.localhost", "http://app.localhost")]
    [InlineData("http://127.0.0.1:8080/", "http://127.0.0.1:8080")]
    [InlineData("http://[::1]:8080", "http://[::1]:8080")]
    public void Urls_are_normalized(string raw, string expected) => Assert.Equal(expected, InstanceUrl.Normalize(raw));

    [Fact]
    public void Test_tokens_have_the_cli_token_shape()
    {
        Assert.True(InstanceUrl.IsCliToken(TestCli.Token));
        Assert.True(InstanceUrl.IsCliToken(TestCli.OtherToken));
    }

    [Fact]
    public async Task Help_lists_every_command()
    {
        Assert.Equal(0, await _cli.RunAsync("--help"));

        foreach (var command in new[] { "login", "logout", "whoami", "link", "db" })
        {
            Assert.Contains(command, _cli.Out, StringComparison.Ordinal);
        }

        Assert.EndsWith("Report a problem: https://github.com/orvanohq/orvano/issues/new/choose", _cli.Out.TrimEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_commands_own_help_stays_as_it_is()
    {
        Assert.Equal(0, await _cli.RunAsync("login", "--help"));

        Assert.DoesNotContain("Report a problem", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Json_results_use_snake_case()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Answers.Session);

        Assert.Equal(0, await _cli.RunAsync("whoami", "--json"));

        var session = _cli.OutJson["session"]!.AsObject();
        Assert.Contains("idle_expires_at", session.Select(p => p.Key));
        Assert.IsType<JsonObject>(_cli.OutJson["account"]);
    }
}
