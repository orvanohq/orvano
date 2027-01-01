using Orvano.Cli.Commands.AgentTokens;
using Orvano.Cli.Core;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary>Agent tokens in the CLI (spec 0033, AC-23): an <c>ora_</c> token as the credential, and <c>agent-tokens</c>.</summary>
public sealed class AgentTokenTests : IDisposable
{
    private const string AgentToken = "ora_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef";
    private const string AgentId = "agt_01jf0000000000000000000000";
    private const string OtherProject = "prj_01jf0000000000000000000009";

    private static readonly string Current = $$"""
        {"id":"{{AgentId}}","project":{"id":"{{TestCli.ProjectId}}","name":"blog"},"name":"Claude Code","scopes":["database.read","database.write"],
         "dry_run_only":true,"secret_hint":"cdef","status":"live","issued_by":{"id":"acc_01jf0000000000000000000000","name":"Ada"},
         "expires_at":"2026-12-08T20:00:00Z","revoked_at":null,"revoked_reason":null,"last_used_at":null,"created_at":"2026-12-08T12:00:00Z","updated_at":"2026-12-08T12:00:00Z"}
        """;

    private static readonly string Issued = $$"""
        {"id":"{{AgentId}}","project_id":"{{TestCli.ProjectId}}","name":"Claude Code","scopes":["database.read"],
         "dry_run_only":false,"secret_hint":"cdef","status":"live","issued_by":{"id":"acc_01jf0000000000000000000000","name":"Ada"},
         "expires_at":"2026-12-08T20:00:00Z","revoked_at":null,"revoked_reason":null,"last_used_at":null,"created_at":"2026-12-08T12:00:00Z","updated_at":"2026-12-08T12:00:00Z","token":"{{AgentToken}}"}
        """;

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    [Fact]
    public async Task Login_with_an_agent_token_checks_it_and_saves_it()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/setup", 200, Answers.Claimed);
        _cli.Api.On(HttpMethod.Get, "/v1/agent_token", 200, Current);

        Assert.Equal(0, await _cli.RunAsync("login", "--url", TestCli.Url, "--token", AgentToken, "--json"));

        Assert.Equal("agent", _cli.OutJson["kind"]!.GetValue<string>());
        Assert.True(_cli.OutJson["saved"]!.GetValue<bool>());
        var saved = _cli.Credentials!["instances"]![TestCli.Url]!;
        Assert.Equal(AgentToken, saved["token"]!.GetValue<string>());
        Assert.Equal(AgentId, saved["session_id"]!.GetValue<string>());
        Assert.Empty(_cli.Api.To(HttpMethod.Get, "/v1/account/session"));
        Assert.Equal($"Bearer {AgentToken}", _cli.Api.To(HttpMethod.Get, "/v1/agent_token")[0].Header("Authorization"));
    }

    [Fact]
    public async Task Whoami_shows_the_agent_from_orvano_token()
    {
        _cli.Env["ORVANO_TOKEN"] = AgentToken;
        _cli.Env["ORVANO_URL"] = TestCli.Url;
        _cli.Api.On(HttpMethod.Get, "/v1/agent_token", 200, Current);

        Assert.Equal(0, await _cli.RunAsync("whoami"));

        Assert.Contains("Kind:         agent", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Claude Code", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("blog (prj_01jf0000000000000000000000)", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Dry run only: yes", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Issued by:    Ada", _cli.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(AgentToken, _cli.Out + _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_saved_agent_token_that_ended_exits_3_and_gets_no_expiry_notice()
    {
        _cli.SignIn(token: AgentToken, expiresAt: _cli.Time.Now.AddHours(1));
        _cli.Api.On(HttpMethod.Get, "/v1/agent_token", _ => Problem(401, "agent_token.expired"));

        Assert.Equal(3, await _cli.RunAsync("whoami"));

        Assert.DoesNotContain("Run orvano login before then", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("agent_token.expired", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logout_revokes_the_agent_token_itself()
    {
        _cli.SignIn(token: AgentToken);
        _cli.Api.On(HttpMethod.Delete, "/v1/agent_token", _ => Empty(204));

        Assert.Equal(0, await _cli.RunAsync("logout", "--json"));

        Assert.True(_cli.OutJson["revoked"]!.GetValue<bool>());
        Assert.Empty(_cli.Credentials!["instances"]!.AsObject());
        Assert.Empty(_cli.Api.To(HttpMethod.Delete, "/v1/account/session"));

        _cli.SignIn(token: AgentToken);
        Assert.Equal(0, await _cli.RunAsync("logout"));
        Assert.Contains("The agent token is revoked.", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Link_writes_the_token_s_own_project_without_listing_projects()
    {
        _cli.SignIn(token: AgentToken);
        _cli.Api.On(HttpMethod.Get, "/v1/agent_token", 200, Current);

        Assert.Equal(0, await _cli.RunAsync("link", "--json"));

        Assert.Equal(TestCli.ProjectId, _cli.OutJson["project"]!["id"]!.GetValue<string>());
        Assert.Empty(_cli.Api.To(HttpMethod.Get, "/v1/projects?limit=200"));
    }

    [Theory]
    [InlineData("--project")]
    [InlineData("ORVANO_PROJECT")]
    [InlineData("link file")]
    public async Task Another_project_is_a_mismatch_with_exit_2(string where)
    {
        _cli.SignIn(token: AgentToken);
        _cli.Api.On(HttpMethod.Get, "/v1/agent_token", 200, Current);
        string[] args = ["db", "migrate", "status", "--json"];
        switch (where)
        {
            case "--project":
                args = [.. args, "--project", OtherProject];
                break;
            case "ORVANO_PROJECT":
                _cli.Env["ORVANO_PROJECT"] = OtherProject;
                break;
            default:
                _cli.Link(projectId: OtherProject);
                break;
        }

        Assert.Equal(2, await _cli.RunAsync(args));

        Assert.Equal("cli.project_mismatch", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains(TestCli.ProjectId, _cli.ErrorJson["error"]!["hint"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Link_refuses_another_project_with_exit_2()
    {
        _cli.SignIn(token: AgentToken);
        _cli.Api.On(HttpMethod.Get, "/v1/agent_token", 200, Current);

        Assert.Equal(2, await _cli.RunAsync("link", "--project", OtherProject, "--json"));

        Assert.Equal("cli.project_mismatch", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Db_migrate_status_uses_the_token_s_project_when_none_is_named()
    {
        _cli.SignIn(token: AgentToken);
        _cli.Api.On(HttpMethod.Get, "/v1/agent_token", 200, Current);
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/migrations?status=applied&limit=200", 200, Answers.Page());
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/schema", 200, """{"version":0,"tables":[]}""");

        Assert.Equal(0, await _cli.RunAsync("db", "migrate", "status", "--json"));

        Assert.Equal(TestCli.ProjectId, _cli.OutJson["project"]!["id"]!.GetValue<string>());
        Assert.Equal(TestCli.ProjectId, _cli.Api.To(HttpMethod.Get, "/v1/db/default/schema")[0].Header("Orvano-Project"));
    }

    [Fact]
    public async Task Agent_tokens_commands_refuse_an_agent_token_with_exit_4()
    {
        _cli.SignIn(token: AgentToken);

        Assert.Equal(4, await _cli.RunAsync("agent-tokens", "list", "--json"));

        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.agent_token_not_allowed", error["code"]!.GetValue<string>());
        Assert.Equal("This command needs a person's CLI login (orvano login). Agent tokens cannot run it.", error["hint"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task Create_sends_the_request_and_prints_the_token_once()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/agent_tokens", 201, Issued);

        Assert.Equal(0, await _cli.RunAsync("agent-tokens", "create", "--name", "Claude Code", "--scope", "database.read", "--scope", "admin", "--expires-in", "30m", "--dry-run-only"));

        Assert.Equal(AgentToken, _cli.Out.Trim());
        Assert.Contains("Shown once. Store it in your agent's MCP or environment settings.", _cli.Error, StringComparison.Ordinal);
        var sent = _cli.Api.To(HttpMethod.Post, "/v1/agent_tokens")[0];
        Assert.Equal(TestCli.ProjectId, sent.Header("Orvano-Project"));
        Assert.NotNull(sent.Header("Idempotency-Key"));
        Assert.Equal("""{"name":"Claude Code","scopes":["database.read","admin"],"expires_in_seconds":1800,"dry_run_only":true}""", sent.Body);
    }

    [Fact]
    public async Task Create_with_dry_run_issues_nothing()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/agent_tokens", 200, Answers.DryRun(Issued.Replace($"\"{AgentToken}\"", "null", StringComparison.Ordinal)));

        Assert.Equal(0, await _cli.RunAsync("agent-tokens", "create", "--name", "Claude Code", "--scope", "database.read", "--dry-run", "--json"));

        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.Null(_cli.OutJson["agent_token"]!["token"]);
        Assert.Equal("true", _cli.Api.Requests[0].Header("Orvano-Dry-Run"));
    }

    [Fact]
    public async Task Create_without_a_name_or_scope_needs_input_when_nobody_is_there()
    {
        _cli.SignIn();
        _cli.Link();

        Assert.Equal(2, await _cli.RunAsync("agent-tokens", "create", "--scope", "database.read", "--json"));
        Assert.Equal("cli.input_required", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal(2, await _cli.RunAsync("agent-tokens", "create", "--name", "A", "--json"));
        Assert.Equal("cli.input_required", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task A_mistyped_option_after_a_scope_is_a_usage_error_not_a_scope()
    {
        _cli.SignIn();
        _cli.Link();

        Assert.Equal(2, await _cli.RunAsync("agent-tokens", "create", "--name", "A", "--scope", "database.read", "--expires", "2h", "--json"));
        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    [Theory]
    [InlineData("8")]
    [InlineData("8x")]
    [InlineData("0h")]
    [InlineData("-1h")]
    [InlineData("307445734561825866m")]
    [InlineData("9223372036854775807d")]
    public async Task A_bad_lifetime_is_refused_before_any_call(string lifetime)
    {
        _cli.SignIn();
        _cli.Link();

        Assert.Equal(2, await _cli.RunAsync("agent-tokens", "create", "--name", "A", "--scope", "database.read", "--expires-in", lifetime, "--json"));

        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    [Theory]
    [InlineData("30m", 1800)]
    [InlineData("8h", 28800)]
    [InlineData("7d", 604800)]
    public void Lifetimes_read_as_seconds(string text, long seconds) =>
        Assert.Equal(seconds, AgentTokenCommands.ParseLifetime(text));

    [Fact]
    public async Task List_asks_for_all_and_revoke_names_the_token()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/agent_tokens?status=all&limit=200", 200, $$"""{"data":[{{Issued}}],"next_cursor":null}""");
        _cli.Api.On(HttpMethod.Delete, $"/v1/agent_tokens/{AgentId}", _ => Empty(204));

        Assert.Equal(0, await _cli.RunAsync("agent-tokens", "list", "--all"));
        Assert.Contains("ora_...cdef", _cli.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(AgentToken, _cli.Out, StringComparison.Ordinal);

        Assert.Equal(0, await _cli.RunAsync("agent-tokens", "revoke", AgentId));
        Assert.Equal("revoked: true", _cli.Out.Trim());
    }

    // covers: AC-23 (spec 0063)
    [Fact]
    public async Task List_shows_where_each_token_came_from()
    {
        _cli.SignIn();
        _cli.Link();
        var fromApp = Issued.Replace("\"token\":", """
            "oauth_client":{"id":"oac_01jf0000000000000000000000","client_id":"https://tools.example.org/client.json","name":"Example tool"},"token":
            """, StringComparison.Ordinal).Replace(AgentId, "agt_01jf0000000000000000000001", StringComparison.Ordinal);
        var trimmed = Issued.Replace("\"token\":", """
            "oauth_client":{"id":"oac_01jf0000000000000000000001","client_id":null,"name":null},"token":
            """, StringComparison.Ordinal).Replace(AgentId, "agt_01jf0000000000000000000002", StringComparison.Ordinal);
        _cli.Api.On(HttpMethod.Get, "/v1/agent_tokens?limit=200", 200, $$"""{"data":[{{Issued}},{{fromApp}},{{trimmed}}],"next_cursor":null}""");

        Assert.Equal(0, await _cli.RunAsync("agent-tokens", "list"));
        var lines = _cli.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("SOURCE", lines[0].Split('\t')[6]);
        Assert.Equal(["person", "oauth:Example tool", "oauth:oac_01jf0000000000000000000001"], lines.Skip(1).Select(l => l.Split('\t')[6]));

        Assert.Equal(0, await _cli.RunAsync("agent-tokens", "list", "--json"));
        Assert.Equal("oauth:Example tool", _cli.OutJson["data"]![1]!["source"]!.GetValue<string>());
    }

    [Fact]
    public async Task Revoke_refuses_an_id_of_another_kind()
    {
        _cli.SignIn();
        _cli.Link();

        Assert.Equal(2, await _cli.RunAsync("agent-tokens", "revoke", "key_01jf0000000000000000000000", "--json"));
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public void The_token_check_takes_both_kinds()
    {
        Assert.True(InstanceUrl.IsCliToken(AgentToken));
        Assert.True(InstanceUrl.IsAgentToken(AgentToken));
        Assert.False(InstanceUrl.IsAgentToken(TestCli.Token));
    }
}
