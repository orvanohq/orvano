using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Dev;
using Orvano.Cli.Core;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano dev</c> (spec 0059) over a fake <c>docker</c> and the fake API.</summary>
public sealed class DevTests : IDisposable
{
    private const string Local = "http://localhost:7480";
    private const string NewToken = "orl_abcdefghjkmnpqrstvwxyz0123456789abcdefghjkmnpqrs";
    private const string Project = "prj_01jf0000000000000000000099";

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    private string Folder => Path.Combine(_cli.ConfigFolder, "dev", "default");

    private JsonObject State => JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "state.json")))!.AsObject();

    private Dictionary<string, string> Env => File.ReadAllLines(Path.Combine(Folder, ".env"))
        .Where(l => !l.StartsWith('#') && l.Contains('=', StringComparison.Ordinal))
        .ToDictionary(l => l[..l.IndexOf('=', StringComparison.Ordinal)], l => l[(l.IndexOf('=', StringComparison.Ordinal) + 1)..], StringComparer.Ordinal);

    private static string Session(string access = "member", string? role = "admin", string email = DevStack.DefaultEmail) => $$"""
        {"session":{"id":"ses_01jf0000000000000000000000","kind":"console","created_at":"2026-12-08T12:00:00Z","last_seen_at":"2026-12-08T12:00:00Z","idle_expires_at":"2027-01-07T12:00:00Z","expires_at":"2027-03-08T12:00:00Z"},
         "account":{"id":"acc_01jf0000000000000000000000","email":"{{email}}","name":"Local admin"},
         "organization":{"id":"org_01jf0000000000000000000000","name":"Local dev","slug":"local-dev"},
         "role":{{(role is null ? "null" : $"\"{role}\"")}},"access":"{{access}}","csrf_token":"csrf-1"}
        """;

    private static HttpResponseMessage WithCookie(int status, string json, string cookie = "cookie-1") =>
        Json(status, json, ("Set-Cookie", $"__Host-orvano_session={cookie}; Path=/; Secure; HttpOnly; SameSite=Lax"));

    private const string Start = """
        {"device_code":"device-1","user_code":"ABCD-EFGH","verification_url":"http://localhost:7480/console/cli/?code=ABCD-EFGH","expires_at":"2026-12-08T12:10:00Z","expires_in":600,"interval":5}
        """;

    private static string Exchanged(string token = NewToken) => $$"""
        {"token":"{{token}}","sessions_ended":0,"ended_client_names":[],
         "session":{"id":"ses_01jf0000000000000000000001","kind":"cli","created_at":"2026-12-08T12:00:00Z","last_seen_at":"2026-12-08T12:00:00Z","idle_expires_at":"2027-01-07T12:00:00Z","expires_at":"2027-03-08T12:00:00Z"},
         "account":{"id":"acc_01jf0000000000000000000000","email":"admin@orvano.localhost","name":"Local admin"},
         "organization":{"id":"org_01jf0000000000000000000000","name":"Local dev","slug":"local-dev"},"role":"admin","access":"member"}
        """;

    /// <summary>The API of a fresh local stack, through every seed step.</summary>
    private void FreshApi(
        string url = Local,
        Func<Sent, HttpResponseMessage>? claim = null,
        Func<Sent, HttpResponseMessage>? smtp = null,
        Func<Sent, HttpResponseMessage>? project = null,
        Func<Sent, HttpResponseMessage>? signOut = null)
    {
        _cli.Api.On(HttpMethod.Get, "/readyz", _ => Empty(502), _ => Json(200, """{"status":"Healthy"}"""));
        _cli.Api.On(HttpMethod.Post, "/v1/setup/claim", claim ?? (_ => WithCookie(201, Session("pending", null))));
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", _ => Json(200, Session("pending", null)), _ => Json(200, Session()));
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins", 201, Start.Replace(Local, url, StringComparison.Ordinal));
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins/ABCD-EFGH/approve", 200, """{"user_code":"ABCD-EFGH","status":"approved"}""");
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins/exchange", _ => Problem(400, "auth.cli_login_pending"), _ => Json(200, Exchanged()));
        _cli.Api.On(HttpMethod.Delete, "/v1/account/session", signOut ?? (_ => Empty(204)));
        _cli.Api.On(HttpMethod.Patch, "/v1/email/smtp", smtp ?? (_ => Json(200, """{"configured":true,"host":"mailpit","port":1025,"security":"none"}""")));
        _cli.Api.On(HttpMethod.Post, "/v1/projects", project ?? (_ => Json(201, $$"""{"id":"{{Project}}","organization_id":"org_01jf0000000000000000000000","name":"local"}""")));
    }

    /// <summary>A stack that one successful <c>up</c> made, then a fresh fake API for the next run.</summary>
    private async Task UpOnceAsync()
    {
        FreshApi();
        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));
        _cli.Api.Requests.Clear();
        _cli.Docker.Runs.Clear();
    }

    // ---- up, from nothing (AC-1, AC-4 to AC-8) ------------------------------------------------------------------

    [Fact]
    public async Task Up_from_nothing_starts_the_stack_seeds_it_and_prints_the_summary()
    {
        FreshApi();

        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));

        var output = _cli.OutJson;
        Assert.Equal("default", output["name"]!.GetValue<string>());
        Assert.Equal("running", output["state"]!.GetValue<string>());
        Assert.Equal(Local, output["url"]!.GetValue<string>());
        Assert.Equal($"{Local}/console/", output["console_url"]!.GetValue<string>());
        Assert.Equal($"{Local}/mail/", output["mail_url"]!.GetValue<string>());
        Assert.Equal("1.2.3", output["image_tag"]!.GetValue<string>());
        Assert.Equal(DevStack.DefaultEmail, output["admin"]!["email"]!.GetValue<string>());
        Assert.Equal(State["admin"]!["password"]!.GetValue<string>(), output["admin"]!["password"]!.GetValue<string>());
        Assert.Equal(Project, output["project"]!["id"]!.GetValue<string>());
        Assert.Equal("local", output["project"]!["name"]!.GetValue<string>());
        Assert.Null(output["linked"]);
        Assert.True(output["created"]!.GetValue<bool>());
        Assert.Equal("", _cli.Error);

        var up = Assert.Single(_cli.Docker.Runs, r => r.Arguments.Contains("up"));
        Assert.Equal("docker", up.File);
        Assert.Equal(
            ["compose", "-p", "orvano-dev-default", "-f", Path.Combine(Folder, "compose.yaml"), "-f", Path.Combine(Folder, "compose.dev.yaml"), "--env-file", Path.Combine(Folder, ".env"),
                "up", "-d", "--wait", "--wait-timeout", "300", "--remove-orphans"],
            up.Arguments);
        Assert.All(_cli.Docker.Runs, r => Assert.NotNull(r.KeepVariable));
    }

    [Fact]
    public async Task Up_writes_fresh_secrets_and_a_random_password_owner_only()
    {
        FreshApi();

        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));

        var env = Env;
        Assert.Matches("^[0-9a-f]{64}$", env["POSTGRES_PASSWORD"]);
        Assert.Equal(32, Convert.FromBase64String(env["ORVANO_MASTER_KEY"]).Length);
        Assert.Equal(32, Convert.FromBase64String(env["ORVANO_EXECUTOR_TOKEN"]).Length);
        Assert.Matches("^[0-9ABCDEFGHJKMNPQRSTVWXYZ]{32}$", env["ORVANO_SETUP_TOKEN"]);
        Assert.Equal("1.2.3", env["ORVANO_VERSION"]);
        Assert.Equal("7480", env["ORVANO_DEV_PORT"]);
        Assert.Equal(Local, env["ORVANO_PUBLIC_URL"]);
        Assert.Equal("devdefault", env["ORVANO_SANDBOX_INSTANCE"]);
        Assert.Equal("10.214.0.0/16", env["ORVANO_SANDBOX_SUBNET_POOL"]);
        Assert.False(env.ContainsKey("ORVANO_RUNTIME_REGISTRY"));

        var state = State;
        Assert.Matches("^[0-9abcdefghjkmnpqrstvwxyz]{24}$", state["admin"]!["password"]!.GetValue<string>());
        Assert.True(state["admin"]!["shown"]!.GetValue<bool>());
        Assert.True(state["claimed"]!.GetValue<bool>());
        Assert.True(state["smtp_saved"]!.GetValue<bool>());
        Assert.Equal("cli", state["image_tag_source"]!.GetValue<string>());
        Assert.Equal("10.214.0.0/16", state["sandbox_pool"]!.GetValue<string>());

        Assert.Equal(DevAssets.Compose, File.ReadAllBytes(Path.Combine(Folder, "compose.yaml")));
        Assert.Equal(DevAssets.DevCompose, File.ReadAllBytes(Path.Combine(Folder, "compose.dev.yaml")));
        Assert.Equal(DevAssets.Caddyfile, File.ReadAllBytes(Path.Combine(Folder, "dev.Caddyfile")));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Folder));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(Folder, ".env")));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(Folder, "state.json")));
        }
    }

    [Fact]
    public async Task Two_stacks_get_different_secrets_passwords_and_pools()
    {
        FreshApi();
        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));
        var first = (Env, State);

        _cli.Docker.Containers = _cli.Docker.Running = _cli.Docker.Volumes = false;
        FreshApi("http://localhost:7481");
        Assert.Equal(0, await _cli.RunAsync("dev", "--name", "shop", "--port", "7481", "--json"));
        var folder = Path.Combine(_cli.ConfigFolder, "dev", "shop");
        var second = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "state.json")))!;
        var secondEnv = File.ReadAllText(Path.Combine(folder, ".env"));

        foreach (var secret in DevStack.SecretNames)
        {
            Assert.DoesNotContain(first.Env[secret], secondEnv, StringComparison.Ordinal);
        }

        Assert.NotEqual(first.State["admin"]!["password"]!.GetValue<string>(), second["admin"]!["password"]!.GetValue<string>());
        Assert.Equal("10.215.0.0/16", second["sandbox_pool"]!.GetValue<string>());
        Assert.Contains("ORVANO_SANDBOX_INSTANCE=devshop", secondEnv, StringComparison.Ordinal);
        Assert.Contains(_cli.Docker.Runs, r => r.Arguments.Take(3).SequenceEqual(["compose", "-p", "orvano-dev-shop"]));
    }

    [Fact]
    public async Task The_seed_claims_with_the_stored_password_and_handles_the_cookie_itself()
    {
        FreshApi();

        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));

        var claim = Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/setup/claim"));
        Assert.Equal(Local, claim.Header("Origin"));
        Assert.Null(claim.Header("Authorization"));
        Assert.Equal(Env["ORVANO_SETUP_TOKEN"], claim.Json!["setup_token"]!.GetValue<string>());
        Assert.Equal(DevStack.DefaultEmail, claim.Json["email"]!.GetValue<string>());
        Assert.Equal("Local admin", claim.Json["name"]!.GetValue<string>());
        Assert.Equal("Local dev", claim.Json["organization_name"]!.GetValue<string>());
        Assert.Equal(State["admin"]!["password"]!.GetValue<string>(), claim.Json["password"]!.GetValue<string>());

        // It waits until the organization lists the admin.
        var reads = _cli.Api.To(HttpMethod.Get, "/v1/account/session");
        Assert.Equal(2, reads.Count);
        Assert.All(reads, r => Assert.Equal("__Host-orvano_session=cookie-1", r.Header("Cookie")));

        var start = Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/account/cli_logins"));
        Assert.Equal("orvano dev on test-box", start.Json!["client_name"]!.GetValue<string>());
        var approve = Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/account/cli_logins/ABCD-EFGH/approve"));
        Assert.Equal("__Host-orvano_session=cookie-1", approve.Header("Cookie"));
        Assert.Equal("csrf-1", approve.Header("Orvano-Csrf"));
        Assert.Equal(Local, approve.Header("Origin"));
        Assert.Equal(2, _cli.Api.To(HttpMethod.Post, "/v1/account/cli_logins/exchange").Count);

        var signOut = Assert.Single(_cli.Api.To(HttpMethod.Delete, "/v1/account/session"));
        Assert.Equal("__Host-orvano_session=cookie-1", signOut.Header("Cookie"));
        Assert.Equal("csrf-1", signOut.Header("Orvano-Csrf"));

        var smtp = Assert.Single(_cli.Api.To(HttpMethod.Patch, "/v1/email/smtp"));
        Assert.Equal($"Bearer {NewToken}", smtp.Header("Authorization"));
        Assert.Equal("""{"host":"mailpit","port":1025,"security":"none","from_address":"no-reply@orvano.localhost","from_name":"Orvano local"}""", smtp.Body);
        Assert.Equal("""{"name":"local"}""", Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/projects")).Body);

        var credentials = _cli.Credentials!;
        Assert.Equal(NewToken, credentials["instances"]![Local]!["token"]!.GetValue<string>());
        Assert.Equal(Local, credentials["default_url"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_seed_keeps_a_saved_default_url()
    {
        _cli.SignIn();
        FreshApi();

        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));

        Assert.Equal(TestCli.Url, _cli.Credentials!["default_url"]!.GetValue<string>());
        Assert.Equal(NewToken, _cli.Credentials!["instances"]![Local]!["token"]!.GetValue<string>());
    }

    [Fact]
    public async Task Up_ignores_the_shell_instance_and_token()
    {
        _cli.Env["ORVANO_URL"] = "https://prod.example.com";
        _cli.Env["ORVANO_TOKEN"] = TestCli.Token;
        _cli.Env["ORVANO_PROJECT"] = "prj_01jf0000000000000000000001";
        FreshApi();

        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));

        Assert.All(_cli.Api.Requests, r => Assert.NotEqual($"Bearer {TestCli.Token}", r.Header("Authorization")));
        Assert.Equal(Local, _cli.OutJson["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task Up_links_the_folder_and_prints_the_password_in_text()
    {
        FreshApi();

        Assert.Equal(0, await _cli.RunAsync("dev", "--link"));

        var link = JsonNode.Parse(File.ReadAllText(Path.Combine(_cli.Work, ".orvano", "link.json")))!;
        Assert.Equal(Local, link["url"]!.GetValue<string>());
        Assert.Equal(Project, link["project_id"]!.GetValue<string>());
        Assert.Contains($"Password: {State["admin"]!["password"]!.GetValue<string>()}", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Inbox:    http://localhost:7480/mail/", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("orvano db migrate new", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Healthy", _cli.Error, StringComparison.Ordinal);
    }

    // ---- up again (AC-5, AC-6, AC-15) ---------------------------------------------------------------------------

    [Fact]
    public async Task A_second_up_seeds_nothing_again_and_does_not_show_the_password()
    {
        await UpOnceAsync();
        _cli.Api.On(HttpMethod.Get, "/readyz", 200, "{}");
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Session(access: "member", role: "admin"));

        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));

        Assert.False(_cli.OutJson["created"]!.GetValue<bool>());
        Assert.Null(_cli.OutJson["admin"]!["password"]);
        Assert.Equal(Project, _cli.OutJson["project"]!["id"]!.GetValue<string>());
        Assert.Equal(
            ["GET /readyz", "GET /v1/account/session"],
            _cli.Api.Requests.Select(r => $"{r.Method} {r.Path}"));
        Assert.Equal($"Bearer {NewToken}", _cli.Api.Requests[1].Header("Authorization"));
    }

    [Fact]
    public async Task A_stale_login_is_replaced_after_a_password_sign_in()
    {
        await UpOnceAsync();
        _cli.Api.On(HttpMethod.Get, "/readyz", 200, "{}");
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", _ => Problem(401, "auth.cli_token_invalid"), _ => Json(200, Session()));
        _cli.Api.On(HttpMethod.Post, "/v1/account/sessions", _ => WithCookie(201, Session(), "cookie-2"));
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins", 201, Start);
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins/ABCD-EFGH/approve", 200, "{}");
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins/exchange", 200, Exchanged(TestCli.OtherToken));
        _cli.Api.On(HttpMethod.Delete, "/v1/account/session", _ => Empty(204));

        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));

        var signIn = Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/account/sessions"));
        Assert.Equal(State["admin"]!["password"]!.GetValue<string>(), signIn.Json!["password"]!.GetValue<string>());
        Assert.Equal(Local, signIn.Header("Origin"));
        Assert.Equal("__Host-orvano_session=cookie-2", Assert.Single(_cli.Api.To(HttpMethod.Delete, "/v1/account/session")).Header("Cookie"));
        Assert.Equal(TestCli.OtherToken, _cli.Credentials!["instances"]![Local]!["token"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_refused_password_sign_in_is_dev_login_failed()
    {
        await UpOnceAsync();
        _cli.Api.On(HttpMethod.Get, "/readyz", 200, "{}");
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", _ => Problem(401, "auth.cli_token_invalid"));
        _cli.Api.On(HttpMethod.Post, "/v1/account/sessions", _ => Problem(401, "auth.invalid_credentials"));

        Assert.Equal(3, await _cli.RunAsync("dev", "--json"));

        Assert.Equal("cli.dev_login_failed", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains("orvano login --url http://localhost:7480", _cli.ErrorJson["error"]!["hint"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_port_moves_the_url_and_signs_in_again()
    {
        await UpOnceAsync();
        const string Moved = "http://localhost:7481";
        _cli.Api.On(HttpMethod.Get, "/readyz", 200, "{}");
        _cli.Api.On(HttpMethod.Post, "/v1/account/sessions", _ => WithCookie(201, Session()));
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Session());
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins", 201, Start);
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins/ABCD-EFGH/approve", 200, "{}");
        _cli.Api.On(HttpMethod.Post, "/v1/account/cli_logins/exchange", 200, Exchanged(TestCli.OtherToken));
        _cli.Api.On(HttpMethod.Delete, "/v1/account/session", _ => Empty(204));

        Assert.Equal(0, await _cli.RunAsync("dev", "--port", "7481", "--json"));

        Assert.Equal(Moved, _cli.OutJson["url"]!.GetValue<string>());
        Assert.Equal("7481", Env["ORVANO_DEV_PORT"]);
        Assert.Equal(Moved, Env["ORVANO_PUBLIC_URL"]);
        Assert.Equal(TestCli.OtherToken, _cli.Credentials!["instances"]![Moved]!["token"]!.GetValue<string>());
        Assert.All(_cli.Api.Requests, r => Assert.StartsWith(Moved, r.Header("Origin") ?? Moved, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_claim_that_already_happened_signs_in_with_the_stored_admin()
    {
        FreshApi(claim: _ => Problem(409, "setup.already_claimed"));
        _cli.Api.On(HttpMethod.Post, "/v1/account/sessions", _ => WithCookie(201, Session()));

        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));

        Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/account/sessions"));
        Assert.True(State["claimed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_claim_already_made_by_someone_else_is_dev_state_lost()
    {
        FreshApi(claim: _ => Problem(409, "setup.already_claimed"));
        _cli.Api.On(HttpMethod.Post, "/v1/account/sessions", _ => Problem(401, "auth.invalid_credentials"));

        Assert.Equal(7, await _cli.RunAsync("dev", "--json"));

        Assert.Equal("cli.dev_state_lost", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_setup_token_the_server_refuses_is_dev_state_lost()
    {
        FreshApi(claim: _ => Problem(400, "setup.token_invalid"));

        Assert.Equal(7, await _cli.RunAsync("dev", "--json"));

        Assert.Equal("cli.dev_state_lost", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_existing_project_name_takes_that_project()
    {
        FreshApi(project: _ => Problem(409, "project.name_taken"));
        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200", 200, Answers.Projects((Project, "local")));

        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));

        Assert.Equal(Project, State["project"]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_interrupted_first_run_carries_on_after_the_claim()
    {
        FreshApi(smtp: _ => Problem(422, "validation.failed"));
        Assert.Equal(6, await _cli.RunAsync("dev", "--json"));
        Assert.True(State["claimed"]!.GetValue<bool>());
        Assert.False(State["admin"]!["shown"]!.GetValue<bool>());

        _cli.Api.Requests.Clear();
        _cli.Api.On(HttpMethod.Get, "/readyz", 200, "{}");
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Session());
        _cli.Api.On(HttpMethod.Patch, "/v1/email/smtp", 200, "{}");

        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));

        Assert.Empty(_cli.Api.To(HttpMethod.Post, "/v1/setup/claim"));
        Assert.Empty(_cli.Api.To(HttpMethod.Post, "/v1/account/cli_logins"));
        Assert.NotNull(_cli.OutJson["admin"]!["password"]);
    }

    [Fact]
    public async Task A_stack_whose_state_folder_is_gone_is_dev_state_lost()
    {
        await UpOnceAsync();
        Directory.Delete(Folder, recursive: true);

        Assert.Equal(7, await _cli.RunAsync("dev", "--json"));

        Assert.Equal("cli.dev_state_lost", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.DoesNotContain(_cli.Docker.Lines, l => l.Contains(" up ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Email_and_project_name_flags_apply_on_first_start_only()
    {
        FreshApi(project: _ => Json(201, $$"""{"id":"{{Project}}","name":"shop"}"""));
        Assert.Equal(0, await _cli.RunAsync("dev", "--email", "ada@example.com", "--project-name", "shop", "--json"));
        Assert.Equal("ada@example.com", Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/setup/claim")).Json!["email"]!.GetValue<string>());
        Assert.Equal("""{"name":"shop"}""", Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/projects")).Body);

        _cli.Api.On(HttpMethod.Get, "/readyz", 200, "{}");
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Session());
        Assert.Equal(0, await _cli.RunAsync("dev", "--email", "bob@example.com", "--project-name", "other"));

        Assert.Contains("--email was ignored", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("--project-name was ignored", _cli.Error, StringComparison.Ordinal);
    }

    // ---- The checks before anything starts (AC-2, AC-3, AC-14) --------------------------------------------------

    [Fact]
    public async Task No_docker_is_docker_unavailable()
    {
        _cli.Docker.Installed = false;

        Assert.Equal(9, await _cli.RunAsync("dev", "--json"));

        Assert.Equal("cli.docker_unavailable", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task A_daemon_that_does_not_answer_is_docker_unavailable()
    {
        _cli.Docker.On("version --format", 1, error: "Cannot connect to the Docker daemon at unix:///var/run/docker.sock.");

        Assert.Equal(9, await _cli.RunAsync("dev", "--json"));

        Assert.Contains("Cannot connect", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Windows_containers_are_docker_unavailable()
    {
        _cli.Docker.ServerOs = "windows";

        Assert.Equal(9, await _cli.RunAsync("dev", "--json"));

        Assert.Contains("windows", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2.24.3")]
    [InlineData("v2.20.0")]
    [InlineData("1.29.2")]
    [InlineData("nonsense")]
    public async Task Compose_older_than_2_24_4_is_too_old(string version)
    {
        _cli.Docker.ComposeVersion = version;

        Assert.Equal(9, await _cli.RunAsync("dev", "--json"));

        Assert.Equal("cli.docker_compose_too_old", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("2.24.4", true)]
    [InlineData("v2.35.1", true)]
    [InlineData("2.35.1-desktop.1", true)]
    [InlineData("2.24", false)]
    [InlineData("2.24.3", false)]
    public void Compose_versions_parse_with_their_v_and_suffix(string text, bool newEnough) =>
        Assert.Equal(newEnough, DevDocker.ParseVersion(text) is { } version && version >= DevDocker.MinimumCompose);

    [Fact]
    public async Task A_busy_port_is_dev_port_in_use()
    {
        _cli.BusyPorts.Add(7480);

        Assert.Equal(7, await _cli.RunAsync("dev", "--json"));

        Assert.Equal("cli.dev_port_in_use", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains("--port", _cli.ErrorJson["error"]!["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(Folder, ".env")));
    }

    [Fact]
    public async Task A_port_this_stack_holds_is_not_in_use()
    {
        await UpOnceAsync();
        _cli.BusyPorts.Add(7480);
        _cli.Api.On(HttpMethod.Get, "/readyz", 200, "{}");
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Session());

        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));
    }

    [Fact]
    public async Task Another_tag_than_the_data_is_dev_version_changed()
    {
        await UpOnceAsync();

        Assert.Equal(7, await _cli.RunAsync("dev", "--image-tag", "v1.3.0", "--json"));

        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.dev_version_changed", error["code"]!.GetValue<string>());
        Assert.Contains("1.2.3", error["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("1.3.0", error["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("orvano dev reset", error["hint"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_flag_tag_is_kept_for_later_starts()
    {
        FreshApi();
        Assert.Equal(0, await _cli.RunAsync("dev", "--image-tag", "0.9.0", "--json"));
        Assert.Equal("flag", State["image_tag_source"]!.GetValue<string>());
        Assert.Contains(_cli.Docker.Lines, l => l.Contains("ghcr.io/orvanohq/orvano:0.9.0 ghcr.io/orvanohq/orvano-executor:0.9.0", StringComparison.Ordinal));

        _cli.Api.On(HttpMethod.Get, "/readyz", 200, "{}");
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Session());
        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));

        Assert.Equal("0.9.0", _cli.OutJson["image_tag"]!.GetValue<string>());
        Assert.Equal("0.9.0", Env["ORVANO_VERSION"]);
    }

    [Fact]
    public async Task A_dev_build_without_its_images_is_dev_images_missing()
    {
        _cli.Docker.ImagesPresent = false;

        Assert.Equal(5, await _cli.RunAsync("dev", "--image-tag", "0.3.0-dev", "--json"));

        Assert.Equal("cli.dev_images_missing", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains("compose.build.yaml build orvano orvano-executor", _cli.ErrorJson["error"]!["hint"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_released_tag_without_its_images_is_left_for_compose_to_pull()
    {
        _cli.Docker.ImagesPresent = false;
        FreshApi();

        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));
    }

    [Fact]
    public async Task A_stack_that_is_not_healthy_is_dev_start_failed()
    {
        _cli.Docker.On(" up -d --wait", _ =>
        {
            _cli.Docker.Containers = _cli.Docker.Running = _cli.Docker.Volumes = true;
            _cli.Docker.Health = "unhealthy";
            return new ProcessResult(1, "", "dependency failed to start: container orvano is unhealthy\n");
        });

        Assert.Equal(1, await _cli.RunAsync("dev", "--json"));

        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.dev_start_failed", error["code"]!.GetValue<string>());
        Assert.Contains("orvano", error["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("orvano dev logs", error["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task A_second_command_while_one_runs_is_dev_busy()
    {
        Directory.CreateDirectory(Folder);
        using var held = new FileStream(Path.Combine(Folder, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        Assert.Equal(7, await _cli.RunAsync("dev", "--json"));

        Assert.Equal("cli.dev_busy", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("--url", "http://localhost:7480")]
    [InlineData("--name", "Shop")]
    [InlineData("--name", "abcdefghijklmn")]
    [InlineData("--port", "80")]
    [InlineData("--port", "70000")]
    [InlineData("--email", "not-an-email")]
    [InlineData("--image-tag", "bad tag")]
    [InlineData("--project-name", "")]
    public async Task Bad_options_are_usage_errors_before_anything_runs(string option, string value)
    {
        Assert.Equal(2, await _cli.RunAsync("dev", option, value, "--json"));

        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Docker.Runs);
        Assert.False(Directory.Exists(Folder));
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("status")]
    [InlineData("logs")]
    [InlineData("reset")]
    public async Task Every_dev_command_refuses_url(string command)
    {
        // covers: AC-19, the local URL comes from --port only.
        Assert.Equal(2, await _cli.RunAsync("dev", command, "--url", "https://orvano.example.com", "--yes", "--json"));

        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Docker.Runs);
    }

    [Fact]
    public async Task Up_dry_run_checks_and_prints_the_plan_but_changes_nothing()
    {
        Assert.Equal(0, await _cli.RunAsync("dev", "--dry-run", "--json"));

        var plan = _cli.OutJson;
        Assert.True(plan["dry_run"]!.GetValue<bool>());
        Assert.Contains("up -d --wait", plan["docker"]![0]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("claim the instance as the local admin", plan["steps"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.False(Directory.Exists(Folder));
        Assert.Empty(_cli.Api.Requests);
        Assert.DoesNotContain(_cli.Docker.Lines, l => l.Contains(" up ", StringComparison.Ordinal));
        Assert.Contains(_cli.Docker.Lines, l => l.StartsWith("version", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_every_pool_taken_a_new_stack_is_a_usage_error_naming_reset()
    {
        // covers: AC-11, a pool is never shared, so the 33rd stack is refused before anything starts.
        await UpOnceAsync();
        var state = File.ReadAllText(Path.Combine(Folder, "state.json"));
        for (var i = 1; i < DevStack.SandboxPools.Count; i++)
        {
            var other = Path.Combine(_cli.ConfigFolder, "dev", $"s{i}");
            Directory.CreateDirectory(other);
            File.WriteAllText(Path.Combine(other, "state.json"),
                state.Replace(DevStack.SandboxPools[0], DevStack.SandboxPools[i], StringComparison.Ordinal));
        }

        // The fake Docker holds one stack; the new one has no containers of its own.
        _cli.Docker.Containers = _cli.Docker.Running = _cli.Docker.Volumes = false;

        Assert.Equal(2, await _cli.RunAsync("dev", "--name", "extra", "--port", "7481", "--json"));

        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains("orvano dev reset", _cli.ErrorJson["error"]!["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain(_cli.Docker.Lines, l => l.Contains(" up ", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(_cli.ConfigFolder, "dev", "extra", ".env")));
    }

    [Fact]
    public async Task A_console_session_that_cannot_be_signed_out_is_only_a_notice()
    {
        // covers: AC-6, the CLI login is saved and the run succeeds; the session ends on its own.
        FreshApi(signOut: _ => Problem(503, "api.unavailable"));

        Assert.Equal(0, await _cli.RunAsync("dev"));

        Assert.Contains("could not be signed out", _cli.Error, StringComparison.Ordinal);
        Assert.Contains(NewToken, File.ReadAllText(_cli.CredentialsPath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("up")]
    [InlineData("stop")]
    public async Task Up_and_stop_write_the_embedded_files_again(string command)
    {
        // covers: AC-13, the state folder's Compose files always match the binary.
        await UpOnceAsync();
        File.WriteAllText(Path.Combine(Folder, "compose.yaml"), "services: {}\n");
        File.WriteAllText(Path.Combine(Folder, "dev.Caddyfile"), ":80 { respond 200 }\n");

        Assert.Equal(0, await _cli.RunAsync("dev", command, "--json"));

        Assert.Equal(DevAssets.Compose, File.ReadAllBytes(Path.Combine(Folder, "compose.yaml")));
        Assert.Equal(DevAssets.Caddyfile, File.ReadAllBytes(Path.Combine(Folder, "dev.Caddyfile")));
    }

    [Fact]
    public async Task Stop_dry_run_stops_nothing()
    {
        // covers: AC-19
        await UpOnceAsync();

        Assert.Equal(0, await _cli.RunAsync("dev", "stop", "--dry-run", "--json"));

        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.DoesNotContain(_cli.Docker.Lines, l => l.EndsWith(" down", StringComparison.Ordinal) || l.StartsWith("rm", StringComparison.Ordinal));
        Assert.True(_cli.Docker.Running);
    }

    [Fact]
    public async Task A_runtime_registry_is_written_and_kept()
    {
        FreshApi();
        Assert.Equal(0, await _cli.RunAsync("dev", "--runtime-registry", "ghcr.io/acme", "--json"));
        Assert.Equal("ghcr.io/acme", Env["ORVANO_RUNTIME_REGISTRY"]);

        _cli.Api.On(HttpMethod.Get, "/readyz", 200, "{}");
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", 200, Session());
        Assert.Equal(0, await _cli.RunAsync("dev", "--json"));

        Assert.Equal("ghcr.io/acme", Env["ORVANO_RUNTIME_REGISTRY"]);
    }

    // ---- The environment docker gets (AC-2a) --------------------------------------------------------------------

    [Theory]
    [InlineData("ORVANO_VERSION", false)]
    [InlineData("orvano_master_key", false)]
    [InlineData("POSTGRES_PASSWORD", false)]
    [InlineData("COMPOSE_FILE", false)]
    [InlineData("COMPOSE_PROJECT_NAME", false)]
    [InlineData("Api__PublicUrl", false)]
    [InlineData("PATH", true)]
    [InlineData("HOME", true)]
    [InlineData("DOCKER_HOST", true)]
    [InlineData("DOCKER_CONFIG", true)]
    public void Only_settings_that_cannot_reach_the_stack_are_passed_to_docker(string name, bool kept) =>
        Assert.Equal(kept, DevDocker.KeepVariable(name));

    [Fact]
    public async Task The_real_runner_removes_what_KeepVariable_refuses()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Environment.SetEnvironmentVariable("ORVANO_DEV_TEST_SECRET", "leak");
        Environment.SetEnvironmentVariable("DOCKER_DEV_TEST_SETTING", "kept");
        try
        {
            var run = await ProcessRunner.RunAsync(new ProcessRun("env", [], KeepVariable: DevDocker.KeepVariable), TestContext.Current.CancellationToken);

            Assert.True(run.Succeeded);
            Assert.DoesNotContain("ORVANO_DEV_TEST_SECRET", run.Output, StringComparison.Ordinal);
            Assert.Contains("DOCKER_DEV_TEST_SETTING=kept", run.Output, StringComparison.Ordinal);
            Assert.Contains("PATH=", run.Output, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORVANO_DEV_TEST_SECRET", null);
            Environment.SetEnvironmentVariable("DOCKER_DEV_TEST_SETTING", null);
        }
    }

    [Fact]
    public async Task The_real_runner_stops_the_program_when_its_output_cannot_be_passed_on()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var full = new FullWriter();
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            ProcessRunner.RunAsync(new ProcessRun("sh", ["-c", "echo $$; echo again; exec sleep 60"], OutputTo: full), TestContext.Current.CancellationToken));

        Assert.Equal("No space left on device", failure.Message);
        Assert.Equal(1, full.Lines);
        Assert.Throws<ArgumentException>(() => System.Diagnostics.Process.GetProcessById(full.First));
    }

    private sealed class FullWriter : StringWriter
    {
        public int Lines { get; private set; }

        public int First { get; private set; }

        public override void WriteLine(string? value)
        {
            Lines++;
            First = int.Parse(value!, System.Globalization.CultureInfo.InvariantCulture);
            throw new IOException("No space left on device");
        }
    }

    [Fact]
    public async Task The_real_runner_reports_a_program_that_is_not_installed()
    {
        var run = await ProcessRunner.RunAsync(new ProcessRun("orvano-no-such-program-0059", []), TestContext.Current.CancellationToken);

        Assert.False(run.Started);
        Assert.False(run.Succeeded);
    }

    [Theory]
    [InlineData("box", "orvano dev on box")]
    [InlineData("bo\u0007x\n", "orvano dev on box")]
    public void The_client_name_has_no_control_characters(string machine, string expected) =>
        Assert.Equal(expected, DevSeed.ClientName(machine));

    [Fact]
    public void The_client_name_is_cut_to_100_characters() =>
        Assert.Equal(100, DevSeed.ClientName(new string('a', 200)).Length);

    // ---- stop (AC-15) -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Stop_brings_the_stack_down_and_removes_only_its_own_sandboxes()
    {
        await UpOnceAsync();
        _cli.Docker.SandboxContainers = "sb1\nsb2\n";

        Assert.Equal(0, await _cli.RunAsync("dev", "stop", "--json"));

        Assert.True(_cli.OutJson["was_running"]!.GetValue<bool>());
        Assert.Contains(_cli.Docker.Lines, l => l.StartsWith("compose -p orvano-dev-default -f", StringComparison.Ordinal) && l.EndsWith(" down", StringComparison.Ordinal));
        Assert.Contains("ps -aq --filter label=orvano.instance=devdefault", _cli.Docker.Lines);
        Assert.Contains("rm -f sb1 sb2", _cli.Docker.Lines);
        Assert.Contains("network ls -q --filter label=orvano.instance=devdefault", _cli.Docker.Lines);
        Assert.DoesNotContain(_cli.Docker.Lines, l => l.Contains(" -v", StringComparison.Ordinal) || l.StartsWith("image", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(Folder, "state.json")));
    }

    [Fact]
    public async Task Stop_of_a_stack_that_is_not_running_says_so()
    {
        Assert.Equal(0, await _cli.RunAsync("dev", "stop"));

        Assert.Contains("is not running", _cli.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(_cli.Docker.Lines, l => l.Contains(" down", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Folder));
    }

    // ---- status (AC-16) -----------------------------------------------------------------------------------------

    [Fact]
    public async Task Status_reports_a_running_stack_and_the_password_only_when_asked()
    {
        await UpOnceAsync();

        Assert.Equal(0, await _cli.RunAsync("dev", "status", "--json"));
        Assert.Equal("running", _cli.OutJson["state"]!.GetValue<string>());
        Assert.Equal(5, _cli.OutJson["services"]!.AsArray().Count);
        Assert.Null(_cli.OutJson["admin"]!["password"]);

        Assert.Equal(0, await _cli.RunAsync("dev", "status", "--show-password", "--json"));
        Assert.Equal(State["admin"]!["password"]!.GetValue<string>(), _cli.OutJson["admin"]!["password"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false, false, false, "not_created")]
    [InlineData(true, false, true, "stopped")]
    [InlineData(false, false, true, "stopped")]
    [InlineData(true, true, true, "running")]
    public async Task Status_derives_the_state_from_docker(bool containers, bool running, bool volumes, string expected)
    {
        _cli.Docker.Containers = containers;
        _cli.Docker.Running = running;
        _cli.Docker.Volumes = volumes;

        Assert.Equal(0, await _cli.RunAsync("dev", "status", "--json"));

        Assert.Equal(expected, _cli.OutJson["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Status_says_unhealthy_when_a_service_fails_its_check()
    {
        _cli.Docker.Containers = _cli.Docker.Running = _cli.Docker.Volumes = true;
        _cli.Docker.Health = "unhealthy";

        Assert.Equal(0, await _cli.RunAsync("dev", "status", "--json"));

        Assert.Equal("unhealthy", _cli.OutJson["state"]!.GetValue<string>());
    }

    [Fact]
    public void Ps_json_reads_as_an_array_and_as_lines()
    {
        var lines = DevDocker.ParseServices("""
            {"Service":"orvano","State":"running","Health":"healthy","Publishers":[]}
            {"Service":"caddy","State":"running","Health":"","Publishers":[{"URL":"127.0.0.1","TargetPort":80,"PublishedPort":7480,"Protocol":"tcp"}]}
            """);
        var array = DevDocker.ParseServices("""[{"Service":"orvano","State":"running","Health":"healthy"},{"Service":"caddy","State":"exited","Health":""}]""");

        Assert.Equal(["caddy", "orvano"], lines.Select(s => s.Service));
        Assert.Equal([7480], lines[0].PublishedPorts);
        Assert.True(lines[0].Healthy);
        Assert.Equal(["caddy", "orvano"], array.Select(s => s.Service));
        Assert.False(array[0].Running);
    }

    [Fact]
    public async Task Status_without_docker_is_docker_unavailable()
    {
        _cli.Docker.Installed = false;

        Assert.Equal(9, await _cli.RunAsync("dev", "status", "--json"));
    }

    // ---- logs (AC-17) -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Logs_of_a_stack_never_made_is_dev_not_created()
    {
        Assert.Equal(5, await _cli.RunAsync("dev", "logs", "--json"));

        Assert.Equal("cli.dev_not_created", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Logs_json_and_follow_together_is_a_usage_error()
    {
        Assert.Equal(2, await _cli.RunAsync("dev", "logs", "--json", "--follow"));

        Assert.Empty(_cli.Docker.Runs);
    }

    [Fact]
    public async Task Logs_json_prints_service_and_text_by_project_name_only()
    {
        await UpOnceAsync();
        _cli.Docker.On(" logs ", 0, "orvano-1  | started\norvano-executor-1  | ready | done\n");

        Assert.Equal(0, await _cli.RunAsync("dev", "logs", "orvano", "--tail", "5", "--json"));

        var line = Assert.Single(_cli.Docker.Lines, l => l.Contains(" logs ", StringComparison.Ordinal));
        Assert.Equal("compose -p orvano-dev-default logs --no-color --tail 5 -- orvano", line);
        var lines = _cli.OutJson["lines"]!.AsArray();
        Assert.Equal("orvano", lines[0]!["service"]!.GetValue<string>());
        Assert.Equal("started", lines[0]!["text"]!.GetValue<string>());
        Assert.Equal("orvano-executor", lines[1]!["service"]!.GetValue<string>());
        Assert.Equal("ready | done", lines[1]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Logs_pass_through_to_stdout()
    {
        await UpOnceAsync();
        _cli.Docker.On(" logs ", 0, "caddy-1  | hello\n");

        Assert.Equal(0, await _cli.RunAsync("dev", "logs", "--follow"));

        Assert.Equal("caddy-1  | hello\n", _cli.Out);
        Assert.Contains(_cli.Docker.Lines, l => l.EndsWith("logs --no-color --tail 200 --follow --", StringComparison.Ordinal));
    }

    // ---- reset (AC-18) ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Reset_without_a_terminal_needs_yes()
    {
        await UpOnceAsync();

        Assert.Equal(8, await _cli.RunAsync("dev", "reset", "--json"));

        Assert.Equal("cli.confirmation_required", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Docker.Runs);
        Assert.True(Directory.Exists(Folder));
    }

    [Fact]
    public async Task Reset_at_a_terminal_asks_first()
    {
        await UpOnceAsync();
        _cli.Terminal = true;
        _cli.Input = "no\n";

        Assert.Equal(8, await _cli.RunAsync("dev", "reset"));
        Assert.True(Directory.Exists(Folder));

        _cli.Input = "yes\n";
        Assert.Equal(0, await _cli.RunAsync("dev", "reset"));
        Assert.False(Directory.Exists(Folder));
    }

    [Fact]
    public async Task Reset_removes_the_stack_its_data_its_sandboxes_and_its_login()
    {
        await UpOnceAsync();

        Assert.Equal(0, await _cli.RunAsync("dev", "reset", "--yes", "--json"));

        Assert.True(_cli.OutJson["removed"]!.GetValue<bool>());
        Assert.True(_cli.OutJson["credential_removed"]!.GetValue<bool>());
        Assert.Contains("compose -p orvano-dev-default down -v --remove-orphans", _cli.Docker.Lines);
        Assert.Contains("image ls -q --filter label=orvano.instance=devdefault", _cli.Docker.Lines);
        Assert.Contains("volume ls -q --filter label=com.docker.compose.project=orvano-dev-default", _cli.Docker.Lines);
        Assert.DoesNotContain(_cli.Docker.Lines, l => l.Contains("image rm", StringComparison.Ordinal) && !l.Contains("-f", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Folder));
        Assert.False(_cli.Credentials!["instances"]!.AsObject().ContainsKey(Local));
        Assert.Null(_cli.Credentials!["default_url"]);
    }

    [Fact]
    public async Task Reset_that_cannot_remove_a_volume_says_which_and_keeps_the_folder()
    {
        await UpOnceAsync();
        _cli.Docker.On("volume ls -q", 0, "orvano-dev-default_postgres-data\n");
        _cli.Docker.On("volume rm", 1, error: "Error response from daemon: volume is in use\n");

        Assert.Equal(1, await _cli.RunAsync("dev", "reset", "--yes", "--json"));

        Assert.Contains("orvano-dev-default_postgres-data", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("volume is in use", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("orvano dev reset", _cli.ErrorJson["error"]!["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(Directory.Exists(Folder));
        Assert.True(_cli.Credentials!["instances"]!.AsObject().ContainsKey(Local));
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("reset")]
    public async Task Sandbox_objects_docker_keeps_are_named(string command)
    {
        await UpOnceAsync();
        _cli.Docker.On("ps -aq --filter label=orvano.instance", 0, "sbx1\n");
        _cli.Docker.On("rm -f sbx1", 1, error: "Error response from daemon: cannot remove\n");
        _cli.Docker.On("network ls -q --filter label=orvano.instance", 0, "net1\n");
        _cli.Docker.On("network rm", 1, error: "network net1 has active endpoints\n");

        Assert.Equal(1, await _cli.RunAsync(command == "reset" ? ["dev", "reset", "--yes", "--json"] : ["dev", "stop", "--json"]));

        var error = _cli.ErrorJson["error"]!;
        Assert.Contains("sbx1", error["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("net1", error["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("orvano dev " + command, error["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(Directory.Exists(Folder));
    }

    // A container may end between the list and the removal: what matters is what is left.
    [Fact]
    public async Task A_failed_removal_that_leaves_nothing_is_fine()
    {
        await UpOnceAsync();
        var listed = 0;
        _cli.Docker.On("ps -aq --filter label=orvano.instance", _ => new ProcessResult(0, listed++ == 0 ? "sbx1\n" : "", ""));
        _cli.Docker.On("rm -f sbx1", 1, error: "No such container: sbx1\n");

        Assert.Equal(0, await _cli.RunAsync("dev", "stop", "--json"));
    }

    [Fact]
    public async Task Reset_again_removes_a_network_the_first_one_left()
    {
        await UpOnceAsync();
        _cli.Docker.Containers = _cli.Docker.Running = _cli.Docker.Volumes = false;
        _cli.Docker.On("network ls -q --filter label=com.docker.compose.project=orvano-dev-default", 0, "net1\n");

        Assert.Equal(0, await _cli.RunAsync("dev", "reset", "--yes", "--json"));

        Assert.Contains("compose -p orvano-dev-default down -v --remove-orphans", _cli.Docker.Lines);
    }

    [Fact]
    public async Task Reset_keeps_another_default_url()
    {
        _cli.SignIn();
        await UpOnceAsync();

        Assert.Equal(0, await _cli.RunAsync("dev", "reset", "--yes"));

        Assert.Equal(TestCli.Url, _cli.Credentials!["default_url"]!.GetValue<string>());
        Assert.True(_cli.Credentials!["instances"]!.AsObject().ContainsKey(TestCli.Url));
    }

    [Fact]
    public async Task Reset_works_by_project_name_when_the_state_folder_is_gone()
    {
        await UpOnceAsync();
        Directory.Delete(Folder, recursive: true);

        Assert.Equal(0, await _cli.RunAsync("dev", "reset", "--yes", "--json"));

        Assert.Contains("compose -p orvano-dev-default down -v --remove-orphans", _cli.Docker.Lines);
        Assert.False(_cli.Docker.Volumes);
    }

    [Fact]
    public async Task Reset_dry_run_removes_nothing()
    {
        await UpOnceAsync();

        Assert.Equal(0, await _cli.RunAsync("dev", "reset", "--dry-run", "--json"));

        Assert.True(_cli.OutJson["dry_run"]!.GetValue<bool>());
        Assert.DoesNotContain(_cli.Docker.Lines, l => l.Contains(" down", StringComparison.Ordinal) || l.StartsWith("rm", StringComparison.Ordinal));
        Assert.True(Directory.Exists(Folder));
    }
}
