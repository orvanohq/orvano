using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano logout</c> and <c>orvano whoami</c> (AC-13), the token and URL rules (AC-12) and the expiry notice.</summary>
public sealed class SessionCommandTests : IDisposable
{
    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    [Fact]
    public async Task Logout_revokes_then_removes_the_saved_token()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Delete, "/v1/account/session", _ => Empty(204));

        Assert.Equal(0, await _cli.RunAsync("logout", "--json"));

        Assert.True(_cli.OutJson["revoked"]!.GetValue<bool>());
        Assert.True(_cli.OutJson["removed"]!.GetValue<bool>());
        Assert.Empty(_cli.Credentials!["instances"]!.AsObject());
        Assert.Null(_cli.Credentials!["default_url"]);
        Assert.Equal($"Bearer {TestCli.Token}", _cli.Api.Requests[0].Header("Authorization"));
    }

    [Fact]
    public async Task Logout_after_a_401_still_removes_the_token()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Delete, "/v1/account/session", _ => Problem(401, "auth.cli_token_invalid"));

        Assert.Equal(0, await _cli.RunAsync("logout", "--json"));

        Assert.False(_cli.OutJson["revoked"]!.GetValue<bool>());
        Assert.True(_cli.OutJson["removed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Logout_keeps_the_file_when_the_server_cannot_answer()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Delete, "/v1/account/session", _ => Problem(503, "service.unavailable"));

        Assert.Equal(9, await _cli.RunAsync("logout"));

        Assert.Contains("orvano logout --local", _cli.Error, StringComparison.Ordinal);
        Assert.NotEmpty(_cli.Credentials!["instances"]!.AsObject());
        Assert.Equal(3, _cli.Api.Requests.Count);
    }

    // The answer was lost, so the server may have revoked the login: the hint never says it did not.
    [Fact]
    public async Task Logout_whose_answer_was_lost_says_the_login_may_be_revoked()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Delete, "/v1/account/session", Broken);

        Assert.Equal(9, await _cli.RunAsync("logout", "--json"));

        var hint = _cli.ErrorJson["error"]!["hint"]!.GetValue<string>();
        Assert.DoesNotContain("Nothing was revoked", hint, StringComparison.Ordinal);
        Assert.Contains("may have revoked", hint, StringComparison.Ordinal);
        Assert.Contains("orvano logout --local", hint, StringComparison.Ordinal);
        Assert.NotEmpty(_cli.Credentials!["instances"]!.AsObject());
    }

    // A login another terminal saved while the revoke was under way stays, also one for the same instance.
    [Theory]
    [InlineData("https://other.example.com")]
    [InlineData(TestCli.Url)]
    public async Task Logout_removes_only_the_login_it_revoked(string saved)
    {
        const string Newer = "orl_zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz";
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Delete, "/v1/account/session", _ =>
        {
            _cli.SignIn(saved, Newer);
            return Empty(204);
        });

        Assert.Equal(0, await _cli.RunAsync("logout", "--json"));

        var left = Assert.Single(_cli.Credentials!["instances"]!.AsObject());
        Assert.Equal(saved, left.Key);
        Assert.Equal(Newer, left.Value!["token"]!.GetValue<string>());
        Assert.Equal(saved, _cli.Credentials!["default_url"]!.GetValue<string>());
    }

    [Fact]
    public async Task Logout_with_no_connection_keeps_the_file()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Delete, "/v1/account/session", Refused);

        Assert.Equal(9, await _cli.RunAsync("logout", "--json"));

        Assert.Equal("cli.network", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.NotEmpty(_cli.Credentials!["instances"]!.AsObject());
    }

    [Fact]
    public async Task Logout_local_removes_the_file_without_a_call()
    {
        _cli.SignIn();

        Assert.Equal(0, await _cli.RunAsync("logout", "--local", "--json"));

        Assert.False(_cli.OutJson["revoked"]!.GetValue<bool>());
        Assert.True(_cli.OutJson["removed"]!.GetValue<bool>());
        Assert.Empty(_cli.Api.Requests);
        Assert.Empty(_cli.Credentials!["instances"]!.AsObject());
    }

    [Fact]
    public async Task Logout_local_text_says_the_login_stays_valid_and_never_that_it_ended()
    {
        _cli.SignIn();

        Assert.Equal(0, await _cli.RunAsync("logout", "--local"));

        Assert.Contains("Removed the saved token", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("stays valid on the server", _cli.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("already ended", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logout_local_dry_run_reports_and_keeps_the_file()
    {
        _cli.SignIn();

        Assert.Equal(0, await _cli.RunAsync("logout", "--local", "--dry-run", "--json"));

        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.True(_cli.OutJson["removed"]!.GetValue<bool>());
        Assert.NotEmpty(_cli.Credentials!["instances"]!.AsObject());
    }

    [Fact]
    public async Task Logout_dry_run_sends_a_dry_run_delete_and_keeps_the_file()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Delete, "/v1/account/session", 200, """{"dry_run":true,"status":204,"result":null,"effects":[]}""");

        Assert.Equal(0, await _cli.RunAsync("logout", "--dry-run", "--json"));

        Assert.Equal("true", _cli.Api.Requests[0].Header("Orvano-Dry-Run"));
        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.False(_cli.OutJson["revoked"]!.GetValue<bool>());
        Assert.NotEmpty(_cli.Credentials!["instances"]!.AsObject());
    }

    [Fact]
    public async Task Logout_with_nothing_saved_does_nothing()
    {
        Assert.Equal(0, await _cli.RunAsync("logout", "--url", TestCli.Url, "--json"));

        Assert.False(_cli.OutJson["revoked"]!.GetValue<bool>());
        Assert.False(_cli.OutJson["removed"]!.GetValue<bool>());
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task Logout_with_orvano_token_revokes_it_and_leaves_the_file_even_on_a_401()
    {
        _cli.SignIn();
        _cli.Env["ORVANO_TOKEN"] = TestCli.OtherToken;
        _cli.Api.On(HttpMethod.Delete, "/v1/account/session", _ => Problem(401, "auth.cli_token_invalid"));

        Assert.Equal(0, await _cli.RunAsync("logout", "--json"));

        Assert.Equal($"Bearer {TestCli.OtherToken}", _cli.Api.Requests[0].Header("Authorization"));
        Assert.False(_cli.OutJson["removed"]!.GetValue<bool>());
        Assert.Equal(TestCli.Token, _cli.Credentials!["instances"]![TestCli.Url]!["token"]!.GetValue<string>());
    }

    [Fact]
    public async Task Whoami_prints_who_and_where_and_refreshes_the_saved_expiry()
    {
        _cli.SignIn(expiresAt: _cli.Time.Now.AddDays(40));
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Answers.Session);

        Assert.Equal(0, await _cli.RunAsync("whoami", "--json"));

        var result = _cli.OutJson;
        Assert.Equal(TestCli.Url, result["url"]!.GetValue<string>());
        Assert.Equal("stored", result["credential"]!.GetValue<string>());
        Assert.Equal("Acme", result["organization"]!["name"]!.GetValue<string>());
        Assert.Equal(TestCli.ProjectId, result["project"]!["id"]!.GetValue<string>());
        Assert.Equal("blog", result["project"]!["name"]!.GetValue<string>());
        Assert.Equal(DateTimeOffset.Parse("2027-03-08T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
            _cli.Credentials!["instances"]![TestCli.Url]!["expires_at"]!.GetValue<DateTimeOffset>());
        Assert.Empty(_cli.Error);
    }

    [Fact]
    public async Task Whoami_with_a_link_file_for_another_url_shows_no_project()
    {
        _cli.SignIn();
        _cli.Link(url: "https://other.example.com");
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Answers.Session);

        Assert.Equal(0, await _cli.RunAsync("whoami", "--url", TestCli.Url, "--json"));

        Assert.Null(_cli.OutJson["project"]);
    }

    [Fact]
    public async Task Whoami_signed_out_exits_3()
    {
        Assert.Equal(3, await _cli.RunAsync("whoami", "--url", TestCli.Url, "--json"));

        Assert.Equal("cli.not_signed_in", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Out);
    }

    [Fact]
    public async Task No_instance_at_all_exits_2()
    {
        Assert.Equal(2, await _cli.RunAsync("whoami", "--json"));

        Assert.Equal("cli.no_instance", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_rejected_saved_token_exits_3_and_keeps_the_file()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", _ => Problem(401, "auth.cli_token_invalid", "The CLI token is not valid.", "Run orvano login."));

        Assert.Equal(3, await _cli.RunAsync("whoami"));

        Assert.Contains("Error: The CLI token is not valid. (auth.cli_token_invalid)", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Hint: Run orvano login.", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Request: req_test", _cli.Error, StringComparison.Ordinal);
        Assert.NotNull(_cli.Credentials!["instances"]![TestCli.Url]);
    }

    [Fact]
    public async Task The_expiry_notice_shows_within_seven_days_and_not_with_json()
    {
        _cli.SignIn(expiresAt: _cli.Time.Now.AddDays(3));
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Answers.Session);

        Assert.Equal(0, await _cli.RunAsync("whoami", "--dry-run"));
        Assert.Contains("ends on 2026-12-11. Run orvano login before then.", _cli.Error, StringComparison.Ordinal);

        Assert.Equal(0, await _cli.RunAsync("whoami", "--dry-run", "--json"));
        Assert.Empty(_cli.Error);
        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Orvano_token_wins_over_the_saved_one_and_is_reported_as_env()
    {
        _cli.SignIn();
        _cli.Env["ORVANO_TOKEN"] = TestCli.OtherToken;
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Answers.Session);

        Assert.Equal(0, await _cli.RunAsync("whoami", "--json"));

        Assert.Equal("env", _cli.OutJson["credential"]!.GetValue<string>());
        Assert.Equal($"Bearer {TestCli.OtherToken}", _cli.Api.Requests[0].Header("Authorization"));
    }

    [Fact]
    public async Task Orvano_token_is_never_sent_to_a_url_from_the_link_file_alone()
    {
        _cli.Env["ORVANO_TOKEN"] = TestCli.Token;
        _cli.Link(url: "https://attacker.example.net");

        Assert.Equal(2, await _cli.RunAsync("whoami", "--json"));

        Assert.Equal("cli.no_instance", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains("ORVANO_URL", _cli.ErrorJson["error"]!["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task A_saved_token_follows_the_link_file_url_only_when_saved_for_it()
    {
        _cli.SignIn();
        _cli.Link(url: "https://attacker.example.net");

        Assert.Equal(3, await _cli.RunAsync("whoami", "--json"));

        Assert.Equal("cli.not_signed_in", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task A_bad_orvano_token_is_refused_before_any_call()
    {
        _cli.Env["ORVANO_TOKEN"] = "ork_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef";

        Assert.Equal(2, await _cli.RunAsync("whoami", "--url", TestCli.Url, "--json"));

        Assert.Equal("cli.token_unsupported", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task A_url_is_normalized_and_the_flag_beats_the_variable()
    {
        _cli.SignIn();
        _cli.Env["ORVANO_URL"] = "https://elsewhere.example.com";
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Answers.Session);

        Assert.Equal(0, await _cli.RunAsync("whoami", "--url", "HTTPS://Orvano.Example.com:443/", "--json"));

        Assert.Equal(TestCli.Url, _cli.OutJson["url"]!.GetValue<string>());
    }
}
