using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano login</c>: the device flow (AC-11), <c>--token</c> (AC-12) and the poll loop (AC-18).</summary>
public sealed class LoginTests : IDisposable
{
    private const string DeviceCode = "dev-code-0123456789abcdefghijklmnopqrstuvwxyz0";

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    private static string Start(string verificationUrl = TestCli.Url + "/console/device/", int expiresIn = 600, int interval = 5) => $$"""
        {"device_code":"{{DeviceCode}}","user_code":"BCDF-GHJK","verification_url":"{{verificationUrl}}","expires_at":"2026-12-08T12:10:00Z","expires_in":{{expiresIn}},"interval":{{interval}}}
        """;

    private static string Exchanged(int ended = 0, string names = "[]") =>
        Answers.Session.TrimEnd().TrimEnd('}') + $$""","token":"{{TestCli.Token}}","sessions_ended":{{ended}},"ended_client_names":{{names}}}""";

    private void Instance() => _cli.Api.On(HttpMethod.Get, "/v1/setup", 200, Answers.Claimed);

    [Fact]
    public async Task The_device_flow_polls_until_approved_then_saves_the_token_and_the_default_url()
    {
        Instance();
        _cli.Terminal = true;
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins", 200, Start());
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins/exchange",
            _ => Problem(409, "auth.cli_login_pending", retryAfter: 5),
            _ => Problem(429, "auth.cli_login_slow_down", retryAfter: 10),
            _ => Json(200, Exchanged(1, """["orvano CLI on old-box"]""")));

        var code = await _cli.RunAsync("login", "--url", TestCli.Url);

        Assert.Equal(0, code);
        Assert.Equal([TestCli.Url + "/console/device/"], _cli.Opened);
        Assert.Contains("BCDF-GHJK", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("ended 1 older CLI login of yours: orvano CLI on old-box", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Signed in to https://orvano.example.com as Ada (ada@example.com).", _cli.Out, StringComparison.Ordinal);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)], _cli.Waits);

        var start = Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/account/cli_logins"));
        Assert.Equal("orvano CLI on test-box", start.Json!["client_name"]!.GetValue<string>());
        Assert.Null(start.Header("Idempotency-Key"));
        Assert.Null(start.Header("Authorization"));
        Assert.All(_cli.Api.To(HttpMethod.Post, "/v1/account/cli_logins/exchange"), e =>
        {
            Assert.Null(e.Header("Idempotency-Key"));
            Assert.Equal(DeviceCode, e.Json!["device_code"]!.GetValue<string>());
        });

        var saved = _cli.Credentials!;
        Assert.Equal(TestCli.Url, saved["default_url"]!.GetValue<string>());
        Assert.Equal(TestCli.Token, saved["instances"]![TestCli.Url]!["token"]!.GetValue<string>());
        Assert.Equal("ada@example.com", saved["instances"]![TestCli.Url]!["account_email"]!.GetValue<string>());
        Assert.Equal("ses_01jf0000000000000000000000", saved["instances"]![TestCli.Url]!["session_id"]!.GetValue<string>());
    }

    // Spec 0031, Config files: a change touches one entry of the file as it is now, so logins from two terminals both stay.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_login_saved_elsewhere_while_this_one_waits_stays(bool secondLogin)
    {
        const string Other = "https://other.example.com";
        _cli.SignIn("https://first.example.com");
        Instance();
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins", 200, Start());
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins/exchange", _ =>
        {
            if (secondLogin)
            {
                _cli.SignIn(Other);
            }

            return Json(200, Exchanged());
        });

        Assert.Equal(0, await _cli.RunAsync("login", "--url", TestCli.Url));

        Assert.Equal(secondLogin, _cli.Credentials!["instances"]!.AsObject().ContainsKey(Other));
        Assert.Equal(TestCli.Token, _cli.Credentials!["instances"]![TestCli.Url]!["token"]!.GetValue<string>());
        Assert.Equal(TestCli.Url, _cli.Credentials!["default_url"]!.GetValue<string>());
    }

    [Fact]
    public async Task Two_logins_at_once_both_stay()
    {
        var urls = Enumerable.Range(0, 20).Select(i => $"https://box{i}.example.com").ToArray();
        await Parallel.ForEachAsync(urls, TestContext.Current.CancellationToken, (url, _) =>
        {
            using var output = new StringWriter();
            var host = _cli.Host(output, output);
            new Core.ConfigStore(host, new Core.Output(host, false)).Update(file => file.Instances[url] = new Core.StoredCredential(TestCli.Token, null, null, null, _cli.Time.Now));
            return ValueTask.CompletedTask;
        });

        Assert.Equal(urls.Order(StringComparer.Ordinal), _cli.Credentials!["instances"]!.AsObject().Select(i => i.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task With_json_the_prompt_is_one_stderr_line_and_stdout_holds_only_the_result()
    {
        Instance();
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins", 200, Start());
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins/exchange", 200, Exchanged());

        Assert.Equal(0, await _cli.RunAsync("login", "--url", TestCli.Url, "--json"));

        var prompt = System.Text.Json.Nodes.JsonNode.Parse(_cli.Error.Trim())!;
        Assert.Equal("BCDF-GHJK", prompt["user_code"]!.GetValue<string>());
        Assert.False(prompt["browser_opened"]!.GetValue<bool>());
        Assert.Empty(_cli.Opened);
        var result = _cli.OutJson;
        Assert.Equal(TestCli.Url, result["url"]!.GetValue<string>());
        Assert.True(result["saved"]!.GetValue<bool>());
        Assert.Equal("developer", result["role"]!.GetValue<string>());
        Assert.Null(result["token"]);
        Assert.Null(result["dry_run"]);
        Assert.Equal("cli", result["session"]!["kind"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_browser_opens_only_when_the_public_url_matches_the_instance()
    {
        Instance();
        _cli.Terminal = true;
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins", 200, Start("https://evil.example.net/console/device/"));
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins/exchange", 200, Exchanged());

        Assert.Equal(0, await _cli.RunAsync("login", "--url", TestCli.Url));

        Assert.Empty(_cli.Opened);
        Assert.Contains("is not https://orvano.example.com, so no browser was opened", _cli.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--no-browser")]
    [InlineData("--no-input")]
    public async Task No_browser_and_no_input_open_nothing(string flag)
    {
        Instance();
        _cli.Terminal = true;
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins", 200, Start());
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins/exchange", 200, Exchanged());

        Assert.Equal(0, await _cli.RunAsync("login", "--url", TestCli.Url, flag));

        Assert.Empty(_cli.Opened);
    }

    [Theory]
    [InlineData(403, "auth.cli_login_denied", 3, "cli.login_denied")]
    [InlineData(404, "auth.cli_login_not_found", 3, "cli.login_expired")]
    [InlineData(503, "service.unavailable", 9, "cli.network")]
    [InlineData(500, "internal.error", 9, "cli.network")]
    public async Task The_exchange_ends_the_loop_on_a_refusal_and_is_never_sent_twice(int status, string apiCode, int exit, string cliCode)
    {
        Instance();
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins", 200, Start());
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins/exchange", _ => Problem(status, apiCode));

        Assert.Equal(exit, await _cli.RunAsync("login", "--url", TestCli.Url, "--json"));

        Assert.Equal(cliCode, _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal(exit, _cli.ErrorJson["exit_code"]!.GetValue<int>());
        Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/account/cli_logins/exchange"));
        Assert.Empty(_cli.Out);
        Assert.Null(_cli.Credentials);
    }

    [Fact]
    public async Task A_broken_exchange_is_not_sent_again_but_a_refused_one_is_retried_at_the_next_poll()
    {
        Instance();
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins", 200, Start());
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins/exchange", Refused, _ => Json(200, Exchanged()));

        Assert.Equal(0, await _cli.RunAsync("login", "--url", TestCli.Url));
        Assert.Equal(2, _cli.Api.To(HttpMethod.Post, "/v1/account/cli_logins/exchange").Count);

        using var broken = new TestCli();
        broken.Api.On(HttpMethod.Get, "/v1/setup", 200, Answers.Claimed);
        broken.Api.On(HttpMethod.Post, "/v1/account/cli_logins", 200, Start());
        broken.Api.On(HttpMethod.Post, "/v1/account/cli_logins/exchange", Broken);

        Assert.Equal(9, await broken.RunAsync("login", "--url", TestCli.Url));
        Assert.Single(broken.Api.To(HttpMethod.Post, "/v1/account/cli_logins/exchange"));
        Assert.Contains("Run orvano login again", broken.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_loop_stops_at_its_own_deadline()
    {
        Instance();
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins", 200, Start(expiresIn: 12, interval: 5));
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins/exchange", _ => Problem(409, "auth.cli_login_pending"));

        Assert.Equal(3, await _cli.RunAsync("login", "--url", TestCli.Url));

        Assert.Contains("(cli.login_expired)", _cli.Error, StringComparison.Ordinal);
        Assert.Equal(2, _cli.Api.To(HttpMethod.Post, "/v1/account/cli_logins/exchange").Count);
    }

    [Fact]
    public async Task Print_token_prints_the_token_and_saves_nothing()
    {
        Instance();
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins", 200, Start());
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins/exchange", 200, Exchanged());

        Assert.Equal(0, await _cli.RunAsync("login", "--url", TestCli.Url, "--print-token", "--name", "ci deploy"));

        Assert.Equal(TestCli.Token, _cli.Out.Trim());
        Assert.Null(_cli.Credentials);
        Assert.Equal("ci deploy", _cli.Api.To(HttpMethod.Post, "/v1/account/cli_logins")[0].Json!["client_name"]!.GetValue<string>());
    }

    [Fact]
    public async Task With_ci_set_and_no_token_it_stops_before_any_call()
    {
        _cli.Env["CI"] = "true";

        Assert.Equal(2, await _cli.RunAsync("login", "--url", TestCli.Url, "--json"));

        Assert.Equal("cli.input_required", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task An_unclaimed_instance_points_at_setup()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/setup", 200, """{"claimed":false}""");

        Assert.Equal(2, await _cli.RunAsync("login", "--url", TestCli.Url));

        Assert.Contains("(cli.instance_unclaimed)", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Hint: Open https://orvano.example.com/console/setup/", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Something_that_is_not_orvano_is_unexpected()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/setup", _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("<html>hi</html>") });

        Assert.Equal(1, await _cli.RunAsync("login", "--url", TestCli.Url));

        Assert.Contains("(cli.unexpected)", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_token_is_checked_with_the_session_and_saved()
    {
        Instance();
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Answers.Session);

        Assert.Equal(0, await _cli.RunAsync("login", "--url", TestCli.Url, "--token", TestCli.Token));

        Assert.Equal($"Bearer {TestCli.Token}", _cli.Api.To(HttpMethod.Get, "/v1/account/session")[0].Header("Authorization"));
        Assert.Null(_cli.Api.To(HttpMethod.Get, "/v1/setup")[0].Header("Authorization"));
        Assert.Equal(TestCli.Token, _cli.Credentials!["instances"]![TestCli.Url]!["token"]!.GetValue<string>());
        Assert.Empty(_cli.Api.To(HttpMethod.Post, "/v1/account/cli_logins"));
    }

    [Fact]
    public async Task A_token_can_come_from_stdin()
    {
        Instance();
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Answers.Session);
        _cli.Input = TestCli.Token + "\n";

        Assert.Equal(0, await _cli.RunAsync("login", "--url", TestCli.Url, "--token", "-"));

        Assert.Equal(TestCli.Token, _cli.Credentials!["instances"]![TestCli.Url]!["token"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("ork_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef")]
    [InlineData("ora_0123456789ABCDEFGHJKMNPQRSTVWXYZ0123456789ABCDEF")]
    [InlineData("orl_0123456789ABCDEFGHJKMNPQRSTVWXYZ0123456789ABCDEF")]
    [InlineData("orl_short")]
    public async Task A_token_of_another_shape_never_leaves_the_machine(string token)
    {
        Assert.Equal(2, await _cli.RunAsync("login", "--url", TestCli.Url, "--token", token, "--json"));

        Assert.Equal("cli.token_unsupported", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains("--print-token", _cli.ErrorJson["error"]!["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task A_dry_run_checks_the_instance_and_starts_nothing()
    {
        Instance();

        Assert.Equal(0, await _cli.RunAsync("login", "--url", TestCli.Url, "--dry-run", "--json"));

        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.False(_cli.OutJson["saved"]!.GetValue<bool>());
        Assert.Single(_cli.Api.Requests);
        Assert.Null(_cli.Credentials);
    }

    [Fact]
    public async Task A_dry_run_with_a_token_checks_it_and_saves_nothing()
    {
        Instance();
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Answers.Session);

        Assert.Equal(0, await _cli.RunAsync("login", "--url", TestCli.Url, "--token", TestCli.Token, "--dry-run", "--json"));

        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.Equal("ada@example.com", _cli.OutJson["account"]!["email"]!.GetValue<string>());
        Assert.Null(_cli.Credentials);
    }

    [Theory]
    [InlineData("http://orvano.example.com", "cli.https_required")]
    [InlineData("https://orvano.example.com/api", "cli.url_invalid")]
    [InlineData("not a url", "cli.url_invalid")]
    public async Task A_bad_url_stops_before_any_call(string url, string code)
    {
        Assert.Equal(2, await _cli.RunAsync("login", "--url", url, "--json"));

        Assert.Equal(code, _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task The_user_agent_names_the_cli_version_and_platform()
    {
        Instance();
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Answers.Session);

        await _cli.RunAsync("login", "--url", TestCli.Url, "--token", TestCli.Token);

        Assert.All(_cli.Api.Requests, r => Assert.Matches(@"^orvano-cli/1\.2\.3 \((macos|linux|windows|unknown); [a-z0-9]+\)$", r.Header("User-Agent")));
    }
}
