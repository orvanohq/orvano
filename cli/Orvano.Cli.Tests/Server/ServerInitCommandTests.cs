using System.Net;
using Orvano.Cli.Commands.Server;
using Orvano.Cli.Core;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests.Server;

/// <summary><c>orvano server init</c> (spec 0089) over a fake <c>docker</c>, the fake API and fake machine seams.</summary>
public sealed class ServerInitCommandTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const string SmtpPassword = "smtp-secret-value-123";
    private const string Cookie = "cookie-value-abc123";

    private static readonly string[] OtherFiles = ["compose.yaml", "Caddyfile", ".init.lock"];

    private readonly TestCli _cli = new();

    public ServerInitCommandTests()
    {
        File.WriteAllText(PasswordFile, Password + "\n");
        File.WriteAllText(SmtpPasswordFile, SmtpPassword + "\n");
    }

    public void Dispose() => _cli.Dispose();

    private string Dir => Path.Combine(_cli.Work, "srv", "orvano");

    private string EnvPath => Path.Combine(Dir, ".env");

    private string PasswordFile => Path.Combine(_cli.Work, "admin-password");

    private string SmtpPasswordFile => Path.Combine(_cli.Work, "smtp-password");

    private Dictionary<string, string> Env => ServerEnv.Read(File.ReadAllText(EnvPath));

    private static string Session(string access = "member", string? role = "admin") => $$"""
        {"session":{"id":"ses_01jf0000000000000000000000","kind":"console"},
         "account":{"id":"acc_01jf0000000000000000000000","email":"ada@example.com","name":"Ada"},
         "role":{{(role is null ? "null" : $"\"{role}\"")}},"access":"{{access}}","csrf_token":"csrf-token-0123456789"}
        """;

    private static HttpResponseMessage WithCookie(int status, string json) =>
        Json(status, json, ("Set-Cookie", $"__Host-orvano_session={Cookie}; Path=/; Secure; HttpOnly; SameSite=Lax"));

    /// <summary>The API of a fresh instance, through every setup step.</summary>
    private void FreshApi(
        bool claimed = false,
        Func<Sent, HttpResponseMessage>? claim = null,
        Func<Sent, HttpResponseMessage>? smtp = null,
        Func<Sent, HttpResponseMessage>? test = null)
    {
        _cli.Api.On(HttpMethod.Get, "/readyz", _ => Empty(502), _ => Json(200, """{"status":"Healthy"}"""));
        _cli.Api.On(HttpMethod.Get, "/v1/setup", 200, claimed ? """{"claimed":true,"local_dev":false}""" : """{"claimed":false,"local_dev":false}""");
        _cli.Api.On(HttpMethod.Post, "/v1/setup/claim", claim ?? (_ => WithCookie(201, Session("pending", null))));
        _cli.Api.On(HttpMethod.Get, "/v1/account/session", _ => Json(200, Session("pending", null)), _ => Json(200, Session()));
        _cli.Api.On(HttpMethod.Patch, "/v1/email/smtp", smtp ?? (_ => Json(200, """{"configured":true}""")));
        _cli.Api.On(HttpMethod.Post, "/v1/email/smtp/test", test ?? (_ => Json(200, """{"to":"ada@example.com","sent_at":"2026-12-14T00:00:00Z"}""")));
        _cli.Api.On(HttpMethod.Delete, "/v1/account/session", _ => Empty(204));
    }

    private string[] Flags(params string[] more) =>
    [
        "server", "init", "--dir", Dir, "--domain", "orvano.example.com", "--admin-email", "ada@example.com", "--admin-password-file", PasswordFile, .. more,
    ];

    private Task<int> RunAsync(params string[] args) => _cli.RunAsync(args);

    /// <summary>No secret of the run is in the output, the errors, the files but .env, or a <c>docker</c> argument (AC-17).</summary>
    private void AssertNoSecretLeaked(params string[] more)
    {
        List<string> secrets = [Password, SmtpPassword, Cookie, "csrf-token-0123456789", .. more];
        if (File.Exists(EnvPath))
        {
            secrets.AddRange(ServerEnv.Generated.Select(name => Env.GetValueOrDefault(name)).OfType<string>());
        }

        var arguments = string.Join('\n', _cli.Docker.Lines);
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, _cli.Out, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, _cli.Error, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, arguments, StringComparison.Ordinal);
            foreach (var file in OtherFiles.Select(f => Path.Combine(Dir, f)).Where(File.Exists))
            {
                Assert.DoesNotContain(secret, File.ReadAllText(file), StringComparison.Ordinal);
            }
        }
    }

    // ---- A fresh install --------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_fresh_install_writes_the_folder_starts_the_stack_and_claims()
    {
        FreshApi();
        _cli.TlsOk = true;
        _cli.Dns.Add(IPAddress.Parse("203.0.113.7"));

        var code = await RunAsync([.. Flags("--no-smtp", "--admin-name", "Ada", "--organization", "Acme"), "--json"]);

        Assert.Equal(0, code);
        var result = _cli.OutJson;
        Assert.Equal(Dir, (string?)result["dir"]);
        Assert.Equal("orvano.example.com", (string?)result["domain"]);
        Assert.Equal("https://orvano.example.com/console/", (string?)result["url"]);
        Assert.Null(result["console_domain"]);
        Assert.DoesNotContain("ORVANO_CONSOLE_DOMAIN", Env.Keys);
        Assert.Equal("1.2.3", (string?)result["version"]);
        Assert.True((bool)result["claimed"]!);
        Assert.False((bool)result["already_claimed"]!);
        Assert.Equal("skipped", (string?)result["smtp"]);
        Assert.Equal("ok", (string?)result["https"]);
        Assert.Empty(result["warnings"]!.AsArray());

        var env = Env;
        Assert.Equal("orvano.example.com", env["ORVANO_DOMAIN"]);
        Assert.Equal("1.2.3", env["ORVANO_VERSION"]);
        Assert.Matches("^[0-9a-f]{64}$", env["POSTGRES_PASSWORD"]);
        Assert.Matches("^[0-9ABCDEFGHJKMNPQRSTVWXYZ]{32}$", env["ORVANO_SETUP_TOKEN"]);
        Assert.Equal(ServerAssets.Compose, File.ReadAllBytes(Path.Combine(Dir, "compose.yaml")));
        Assert.Equal(ServerAssets.Caddyfile, File.ReadAllBytes(Path.Combine(Dir, "Caddyfile")));
        Assert.DoesNotContain(Directory.EnumerateFiles(Dir), path => path.EndsWith(".tmp", StringComparison.Ordinal));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(ServerFolder.FolderMode, File.GetUnixFileMode(Dir));
            Assert.Equal(ServerFolder.SecretMode, File.GetUnixFileMode(EnvPath));
            Assert.Equal(ServerFolder.SharedMode, File.GetUnixFileMode(Path.Combine(Dir, "compose.yaml")));
            Assert.Equal(ServerFolder.SharedMode, File.GetUnixFileMode(Path.Combine(Dir, "Caddyfile")));
        }

        // Every docker call names the folder's files and takes --env-file, never a value, with the scrubbed environment.
        var compose = _cli.Docker.Runs.Where(r => r.Arguments.Contains("--project-name")).ToList();
        Assert.Contains(compose, r => string.Join(' ', r.Arguments).EndsWith("pull --policy missing", StringComparison.Ordinal));
        Assert.Contains(compose, r => string.Join(' ', r.Arguments).EndsWith("up --detach --remove-orphans", StringComparison.Ordinal));
        Assert.All(compose, r => Assert.Contains(EnvPath, r.Arguments));
        Assert.All(_cli.Docker.Runs, r => Assert.False(r.KeepVariable!("ORVANO_DOMAIN")));
        Assert.DoesNotContain(_cli.Docker.Lines, line => line.Contains("compose", StringComparison.Ordinal) && line.Contains(" config", StringComparison.Ordinal));
        Assert.DoesNotContain(_cli.Docker.Lines, line => line.StartsWith("inspect", StringComparison.Ordinal) && !line.Contains("--format", StringComparison.Ordinal));

        // The claim went to orvano's own address as localhost, with the setup token from .env.
        var claim = Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/setup/claim"));
        Assert.Equal("localhost", claim.Header("Host"));
        Assert.Equal("http://localhost", claim.Header("Origin"));
        Assert.Equal(env["ORVANO_SETUP_TOKEN"], (string?)claim.Json!["setup_token"]);
        Assert.Equal("ada@example.com", (string?)claim.Json["email"]);
        Assert.Equal("Ada", (string?)claim.Json["name"]);
        Assert.Equal("Acme", (string?)claim.Json["organization_name"]);
        Assert.Equal(Password, (string?)claim.Json["password"]);
        var signOut = Assert.Single(_cli.Api.To(HttpMethod.Delete, "/v1/account/session"));
        Assert.Equal($"__Host-orvano_session={Cookie}", signOut.Header("Cookie"));
        Assert.Equal("csrf-token-0123456789", signOut.Header("Orvano-Csrf"));
        Assert.Empty(_cli.Api.To(HttpMethod.Patch, "/v1/email/smtp"));
        Assert.False(File.Exists(_cli.CredentialsPath));
        AssertNoSecretLeaked();
    }

    [Fact]
    public async Task A_fresh_install_makes_the_backup_folder_for_the_image_user_before_the_start()
    {
        FreshApi();
        _cli.TlsOk = true;

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(0, code);
        var backups = Path.Combine(Dir, "backups");
        Assert.Equal(backups, Env["ORVANO_BACKUP_PATH"]);
        Assert.True(Directory.Exists(backups));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(ServerFolder.FolderMode, File.GetUnixFileMode(backups));
        }

        // chown 1654:1654 as an argument list, before Compose could make the folder itself as root.
        var chown = _cli.Docker.Runs.FindIndex(r => r.File == "chown");
        Assert.True(chown >= 0);
        Assert.Equal(["1654:1654", backups], _cli.Docker.Runs[chown].Arguments);
        Assert.True(chown < _cli.Docker.Runs.FindIndex(r => string.Join(' ', r.Arguments).EndsWith("up --detach --remove-orphans", StringComparison.Ordinal)));
        AssertNoSecretLeaked();
    }

    [Fact]
    public async Task A_rerun_repairs_the_backup_folder_owner_and_a_failed_chown_stops_it()
    {
        ExistingFolder();
        var backups = Path.Combine(Dir, "backups");
        Directory.CreateDirectory(backups);
        FreshApi(claimed: true);
        _cli.Docker.On($"1654:1654 {backups}", 1, "", "chown: Operation not permitted\n");

        var code = await RunAsync("server", "init", "--dir", Dir, "--json");

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Equal("cli.server_backup_folder", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains(_cli.Docker.Runs, r => r.File == "chown" && r.Arguments.SequenceEqual(["1654:1654", backups]));
        Assert.DoesNotContain(_cli.Docker.Lines, line => line.EndsWith("up --detach --remove-orphans", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_rerun_refuses_a_backup_path_that_holds_the_servers_own_files()
    {
        FreshApi();
        Assert.Equal(0, await RunAsync([.. Flags("--no-smtp"), "--json"]));
        await File.AppendAllTextAsync(EnvPath, "ORVANO_BACKUP_PATH=.\n", TestContext.Current.CancellationToken);
        _cli.Docker.Runs.Clear();

        Assert.Equal(ExitCodes.Invalid, await RunAsync([.. Flags("--no-smtp"), "--json"]));

        Assert.Contains("ORVANO_BACKUP_PATH", (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain(_cli.Docker.Runs, r => r.File == "chown" || r.Arguments.Contains("up"));
    }

    [Fact]
    public async Task A_folder_holding_only_a_backups_folder_is_still_a_fresh_install()
    {
        Directory.CreateDirectory(Path.Combine(Dir, "backups", "bkp_copied"));
        FreshApi();

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(0, code);
        Assert.True(Directory.Exists(Path.Combine(Dir, "backups", "bkp_copied")));
    }

    [Fact]
    public async Task The_text_summary_names_the_next_steps_and_the_backup()
    {
        FreshApi();
        _cli.TlsOk = true;

        var code = await RunAsync(Flags("--no-smtp"));

        Assert.Equal(0, code);
        Assert.Contains("Orvano is running at https://orvano.example.com/console/", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Sign in at https://orvano.example.com/console/ as ada@example.com.", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("orvano login --url https://orvano.example.com", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("*.sites.orvano.example.com", _cli.Out, StringComparison.Ordinal);
        Assert.Contains($"Back up {EnvPath}", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("has no A or AAAA record yet", _cli.Out, StringComparison.Ordinal);
        AssertNoSecretLeaked();
    }

    [Fact]
    public async Task Smtp_flags_save_smtp_and_send_the_test_to_the_admin()
    {
        FreshApi();
        _cli.TlsOk = true;

        var code = await RunAsync([.. Flags("--smtp-host", "smtp.example.com", "--smtp-security", "tls", "--smtp-username", "mailer",
            "--smtp-password-file", SmtpPasswordFile, "--smtp-from", "hello@example.com", "--smtp-from-name", "Acme"), "--json"]);

        Assert.Equal(0, code);
        Assert.Equal("saved", (string?)_cli.OutJson["smtp"]);
        var save = Assert.Single(_cli.Api.To(HttpMethod.Patch, "/v1/email/smtp"));
        Assert.Equal("smtp.example.com", (string?)save.Json!["host"]);
        Assert.Equal(465, (int)save.Json["port"]!);
        Assert.Equal("tls", (string?)save.Json["security"]);
        Assert.Equal("mailer", (string?)save.Json["username"]);
        Assert.Equal(SmtpPassword, (string?)save.Json["password"]);
        Assert.Equal("hello@example.com", (string?)save.Json["from_address"]);
        Assert.Equal("Acme", (string?)save.Json["from_name"]);
        Assert.Equal("csrf-token-0123456789", save.Header("Orvano-Csrf"));
        Assert.Equal("http://localhost", save.Header("Origin"));
        var test = Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/email/smtp/test"));
        Assert.Equal("ada@example.com", (string?)test.Json!["to"]);
        AssertNoSecretLeaked();
    }

    [Fact]
    public async Task A_terminal_asks_every_answer_in_order()
    {
        FreshApi();
        _cli.TlsOk = true;
        _cli.Terminal = true;
        _cli.Input = string.Join('\n',
            "203.0.113.7", "Orvano.Example.com", // an IP is asked again
            "ada@example.com", "", "Acme",
            "short", "short", Password, "different-password", Password, Password,
            "y", "smtp.example.com", "none", "", "mailer", SmtpPassword, "", "") + "\n";

        var code = await RunAsync("server", "init", "--dir", Dir);

        Assert.Equal(0, code);
        Assert.Contains(ServerAnswers.PasswordRule, _cli.Error, StringComparison.Ordinal);
        Assert.Contains("The password is shorter than 12 characters.", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("The two passwords differ.", _cli.Error, StringComparison.Ordinal);
        var claim = Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/setup/claim"));
        Assert.Equal("Admin", (string?)claim.Json!["name"]);
        Assert.Equal("Acme", (string?)claim.Json["organization_name"]);
        Assert.Equal(Password, (string?)claim.Json["password"]);
        Assert.Equal("orvano.example.com", Env["ORVANO_DOMAIN"]);
        var save = Assert.Single(_cli.Api.To(HttpMethod.Patch, "/v1/email/smtp"));
        Assert.Equal(25, (int)save.Json!["port"]!);
        Assert.Equal("none", (string?)save.Json["security"]);
        Assert.Equal("no-reply@orvano.example.com", (string?)save.Json["from_address"]);
        Assert.Equal(SmtpPassword, (string?)save.Json["password"]);
        Assert.Null(save.Json["from_name"]);
        AssertNoSecretLeaked();
    }

    [Fact]
    public async Task A_typed_from_name_the_server_would_refuse_is_asked_again()
    {
        FreshApi();
        _cli.TlsOk = true;
        _cli.Terminal = true;
        _cli.Input = string.Join('\n',
            "orvano.example.com", "ada@example.com", "", "", Password, Password,
            "y", "smtp.example.com", "", "", "", "", new string('x', 101), "Acme mail") + "\n";

        var code = await RunAsync("server", "init", "--dir", Dir);

        Assert.True(code == 0, _cli.Error);
        Assert.Contains("Use up to 100 characters with no control characters.", _cli.Error, StringComparison.Ordinal);
        Assert.Equal("Acme mail", (string?)Assert.Single(_cli.Api.To(HttpMethod.Patch, "/v1/email/smtp")).Json!["from_name"]);
    }

    /// <summary>Compose expands <c>$</c> and cuts at <c> #</c> in a value with no quotes, so the path is written in some.</summary>
    [Fact]
    public async Task A_folder_compose_would_misread_is_quoted_in_env()
    {
        FreshApi();
        var dir = Path.Combine(_cli.Work, "srv", "a$b #1");

        var code = await RunAsync("server", "init", "--dir", dir, "--domain", "localhost", "--admin-email", "ada@example.com", "--admin-password-file", PasswordFile, "--no-smtp", "--json");

        Assert.True(code == 0, _cli.Error);
        Assert.Contains($"\nORVANO_BACKUP_PATH='{dir}/backups'\n", await File.ReadAllTextAsync(Path.Combine(dir, ".env"), TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Equal(["1654:1654", $"{dir}/backups"], Assert.Single(_cli.Docker.Runs, r => r.File == "chown").Arguments);
    }

    [Fact]
    public async Task Localhost_checks_no_dns_or_https()
    {
        FreshApi();

        var code = await RunAsync("server", "init", "--dir", Dir, "--domain", "localhost", "--admin-email", "ada@example.com", "--admin-password-file", PasswordFile,
            "--no-smtp", "--json");

        Assert.Equal(0, code);
        Assert.Equal("local", (string?)_cli.OutJson["https"]);
        Assert.Equal("https://localhost/console/", (string?)_cli.OutJson["url"]);
    }

    [Fact]
    public async Task A_pending_certificate_is_a_warning_not_a_failure()
    {
        FreshApi();

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(0, code);
        Assert.Equal("pending", (string?)_cli.OutJson["https"]);
        Assert.Contains(_cli.OutJson["warnings"]!.AsArray(), w => ((string?)w)!.Contains("HTTPS for orvano.example.com is not ready yet", StringComparison.Ordinal));
    }

    // ---- The checks (AC-7) ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Not_linux_is_unsupported()
    {
        _cli.Os = "macos";

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Unavailable, code);
        Assert.Equal("cli.server_unsupported", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.False(Directory.Exists(Dir));
    }

    [Fact]
    public async Task An_old_engine_is_refused()
    {
        _cli.Docker.EngineVersion = "24.0.7";

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Unavailable, code);
        Assert.Equal("cli.docker_engine_too_old", (string?)_cli.ErrorJson["error"]!["code"]);
    }

    [Theory]
    [InlineData("""["name=seccomp,profile=builtin","name=rootless"]""")]
    [InlineData("""["name=userns","name=seccomp,profile=builtin"]""")]
    public async Task Rootless_or_userns_docker_is_unsupported(string options)
    {
        _cli.Docker.SecurityOptions = options;

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Unavailable, code);
        Assert.Equal("cli.server_unsupported", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("socket proxy", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_docker_that_does_not_say_whether_it_is_rootless_is_refused()
    {
        _cli.Docker.On("info --format {{json .SecurityOptions}}", 1, error: "ERROR: permission denied\n");

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Unavailable, code);
        Assert.Equal("cli.docker_unavailable", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("permission denied", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        Assert.False(File.Exists(EnvPath));
    }

    [Fact]
    public async Task An_old_compose_is_refused()
    {
        _cli.Docker.ComposeVersion = "2.20.2";

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Unavailable, code);
        Assert.Equal("cli.docker_compose_too_old", (string?)_cli.ErrorJson["error"]!["code"]);
    }

    [Fact]
    public async Task Leftover_state_of_a_removed_folder_is_refused()
    {
        _cli.Docker.ServerLeftovers = true;

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Conflict, code);
        Assert.Equal("cli.server_state_exists", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("docker compose -p orvano down -v", (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
        Assert.False(File.Exists(EnvPath));
    }

    [Theory]
    [InlineData(80, false)]
    [InlineData(443, false)]
    [InlineData(443, true)]
    public async Task A_busy_port_is_refused(int port, bool udp)
    {
        _cli.BusyBinds.Add((port, udp));

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Conflict, code);
        Assert.Equal("cli.server_port_in_use", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains($"{(udp ? "UDP port" : "Port")} {port}", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        Assert.False(File.Exists(EnvPath));
        Assert.Contains("coolify-and-dokploy", (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_small_machine_and_a_taken_sandbox_range_are_warnings()
    {
        FreshApi();
        _cli.TlsOk = true;
        _cli.Cpus = 1;
        _cli.Memory = 2L * 1024 * 1024 * 1024;
        _cli.Free = 5L * 1024 * 1024 * 1024;
        _cli.Interfaces.Add(IPAddress.Parse("10.213.4.1"));

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(0, code);
        var warnings = _cli.OutJson["warnings"]!.AsArray().Select(w => (string)w!).ToList();
        Assert.Contains(warnings, w => w.Contains("1 CPU", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("2 GiB of memory", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("5 GiB is free", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("ORVANO_SANDBOX_SUBNET_POOL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_relative_dir_is_a_usage_error()
    {
        var code = await RunAsync("server", "init", "--dir", "orvano", "--json");

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Equal("cli.usage", (string?)_cli.ErrorJson["error"]!["code"]);
    }

    [Fact]
    public async Task A_folder_with_other_files_is_refused()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(Path.Combine(Dir, "notes.txt"), "mine");
        var mode = OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(Dir);

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Conflict, code);
        Assert.Equal("cli.server_dir_not_empty", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.False(File.Exists(EnvPath));

        // Refused before anything changed: no lock file, the folder's mode as it was, and Docker never started.
        Assert.Equal(["notes.txt"], Directory.EnumerateFileSystemEntries(Dir).Select(Path.GetFileName));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(mode, File.GetUnixFileMode(Dir));
        }

        Assert.DoesNotContain(_cli.Docker.Lines, line => line.Contains(" pull ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_folder_with_other_files_is_refused_before_any_prompt()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(Path.Combine(Dir, "notes.txt"), "mine");
        _cli.Terminal = true;
        _cli.Input = "";

        var code = await RunAsync("server", "init", "--dir", Dir, "--image-tag", "0.4.0", "--json");

        Assert.Equal(ExitCodes.Conflict, code);
        Assert.Equal("cli.server_dir_not_empty", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.DoesNotContain("Domain", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Leftovers_of_a_run_cut_short_are_cleared()
    {
        FreshApi();
        _cli.TlsOk = true;
        Directory.CreateDirectory(Dir);
        File.WriteAllText(Path.Combine(Dir, ".env.0123456789abcdef0123456789abcdef.tmp"), "half");
        File.WriteAllText(Path.Combine(Dir, "compose.yaml"), "old");

        var code = await RunAsync(Flags("--no-smtp"));

        Assert.Equal(0, code);
        Assert.DoesNotContain(Directory.EnumerateFiles(Dir), path => path.EndsWith(".tmp", StringComparison.Ordinal));
        Assert.Equal(ServerAssets.Compose, File.ReadAllBytes(Path.Combine(Dir, "compose.yaml")));
    }

    [Fact]
    public async Task A_dev_build_needs_an_image_tag()
    {
        _cli.CliVersion = "0.3.0-dev";

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--image-tag", (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_image_tag_sets_the_version()
    {
        FreshApi();
        _cli.TlsOk = true;
        _cli.CliVersion = "0.3.0-dev";

        var code = await RunAsync([.. Flags("--no-smtp", "--image-tag", "v0.3.0-alpha.3"), "--json"]);

        Assert.Equal(0, code);
        Assert.Equal("0.3.0-alpha.3", Env["ORVANO_VERSION"]);
    }

    // ---- Flags and input (AC-8, AC-9) -------------------------------------------------------------------------------

    [Theory]
    [InlineData("--domain")]
    [InlineData("--admin-email")]
    [InlineData("--admin-password-file")]
    [InlineData("--smtp-host")]
    public async Task A_missing_flag_with_no_terminal_is_input_required(string missing)
    {
        string[] all = ["--domain", "orvano.example.com", "--admin-email", "ada@example.com", "--admin-password-file", PasswordFile];
        var args = new List<string> { "server", "init", "--dir", Dir, "--json" };
        for (var i = 0; i < all.Length; i += 2)
        {
            if (all[i] != missing)
            {
                args.AddRange([all[i], all[i + 1]]);
            }
        }

        if (missing != "--smtp-host")
        {
            args.Add("--no-smtp");
        }

        var code = await RunAsync([.. args]);

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Equal("cli.input_required", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains(missing, (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
        Assert.False(File.Exists(EnvPath));
    }

    [Theory]
    [InlineData("--domain", "203.0.113.7")]
    [InlineData("--domain", "example")]
    [InlineData("--admin-email", "not-an-email")]
    [InlineData("--smtp-security", "ssl")]
    [InlineData("--smtp-port", "70000")]
    public async Task A_bad_flag_value_is_input_invalid(string flag, string value)
    {
        var args = Flags("--smtp-host", "smtp.example.com", "--smtp-from", "hello@example.com").ToList();
        var at = args.IndexOf(flag);
        if (at >= 0)
        {
            args[at + 1] = value;
        }
        else
        {
            args.AddRange([flag, value]);
        }

        var code = await RunAsync([.. args, "--json"]);

        Assert.Equal(ExitCodes.Invalid, code);
        Assert.Equal("cli.input_invalid", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains(flag, (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_username_without_a_password_file_is_a_usage_error()
    {
        var code = await RunAsync([.. Flags("--smtp-host", "smtp.example.com", "--smtp-from", "hello@example.com", "--smtp-username", "mailer"), "--json"]);

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--smtp-password-file", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_smtp_with_smtp_flags_is_a_usage_error()
    {
        var code = await RunAsync([.. Flags("--no-smtp", "--smtp-host", "smtp.example.com"), "--json"]);

        Assert.Equal(ExitCodes.Usage, code);
    }

    [Fact]
    public async Task A_short_password_file_is_refused()
    {
        File.WriteAllText(PasswordFile, "tiny-pw\n");

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Invalid, code);
        Assert.Equal("cli.input_invalid", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.DoesNotContain("tiny-pw", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_password_from_standard_input_has_its_newline_removed()
    {
        FreshApi();
        _cli.TlsOk = true;
        _cli.Input = Password + "\n";

        var code = await RunAsync("server", "init", "--dir", Dir, "--domain", "orvano.example.com", "--admin-email", "ada@example.com",
            "--admin-password-file", "-", "--no-smtp");

        Assert.Equal(0, code);
        Assert.Equal(Password, (string?)Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/setup/claim")).Json!["password"]);
    }

    // ---- The claim (AC-12) ------------------------------------------------------------------------------------------

    private static HttpResponseMessage Breached(Sent _) =>
        Problem(400, "request.validation_failed", "The request is not valid.",
            errors: """[{"in":"body","field":"password","code":"breached","detail":"This password appeared in a known data breach."}]""");

    [Fact]
    public async Task A_refused_password_is_asked_again_in_a_terminal()
    {
        FreshApi(claim: Breached);
        _cli.Api.On(HttpMethod.Post, "/v1/setup/claim", _ => WithCookie(201, Session("pending", null)));
        _cli.TlsOk = true;
        _cli.Terminal = true;
        _cli.Input = string.Join('\n', "orvano.example.com", "ada@example.com", "", "", Password, Password, "n", "another-good-password", "another-good-password") + "\n";

        var code = await RunAsync("server", "init", "--dir", Dir);

        Assert.Equal(0, code);
        Assert.Contains("This password appeared in a known data breach.", _cli.Error, StringComparison.Ordinal);
        var claims = _cli.Api.To(HttpMethod.Post, "/v1/setup/claim");
        Assert.Equal(2, claims.Count);
        Assert.Equal("another-good-password", (string?)claims[1].Json!["password"]);
        AssertNoSecretLeaked("another-good-password");
    }

    [Fact]
    public async Task A_refused_password_from_a_file_stops_with_the_reason()
    {
        FreshApi(claim: Breached);

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Invalid, code);
        Assert.Equal("request.validation_failed", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/setup/claim"));
        AssertNoSecretLeaked();
    }

    [Fact]
    public async Task An_unreachable_container_points_at_the_browser()
    {
        _cli.Api.On(HttpMethod.Get, "/readyz", _ => Empty(502));

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Unavailable, code);
        Assert.Equal("cli.server_unreachable", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("https://orvano.example.com/console/setup/", (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain(Env["ORVANO_SETUP_TOKEN"], _cli.Error, StringComparison.Ordinal);
    }

    // ---- SMTP failures are warnings (AC-13) -------------------------------------------------------------------------

    [Fact]
    public async Task A_failed_smtp_save_is_a_warning()
    {
        FreshApi(smtp: _ => Problem(400, "request.validation_failed", errors: """[{"in":"body","field":"host","code":"invalid","detail":"The host is not valid."}]"""));
        _cli.TlsOk = true;

        var code = await RunAsync([.. Flags("--smtp-host", "smtp.example.com", "--smtp-from", "hello@example.com"), "--json"]);

        Assert.Equal(0, code);
        Assert.Equal("failed", (string?)_cli.OutJson["smtp"]);
        Assert.Contains(_cli.OutJson["warnings"]!.AsArray(), w => ((string)w!).StartsWith("SMTP was not saved: host: The host is not valid", StringComparison.Ordinal));
        Assert.Empty(_cli.Api.To(HttpMethod.Post, "/v1/email/smtp/test"));
        Assert.Single(_cli.Api.To(HttpMethod.Delete, "/v1/account/session"));
    }

    [Fact]
    public async Task A_failed_test_email_is_a_warning_with_the_mail_servers_error()
    {
        FreshApi(test: _ => Problem(502, "email.send_failed", $"The mail server answered: 535 authentication failed for {SmtpPassword}"));
        _cli.TlsOk = true;

        var code = await RunAsync([.. Flags("--smtp-host", "smtp.example.com", "--smtp-from", "hello@example.com", "--smtp-username", "mailer",
            "--smtp-password-file", SmtpPasswordFile), "--json"]);

        Assert.Equal(0, code);
        Assert.Equal("test_failed", (string?)_cli.OutJson["smtp"]);
        Assert.Contains(_cli.OutJson["warnings"]!.AsArray(), w => ((string)w!).Contains("535 authentication failed for [redacted]", StringComparison.Ordinal));
        AssertNoSecretLeaked();
    }

    // ---- Start and health (AC-11) -----------------------------------------------------------------------------------

    [Fact]
    public async Task An_unhealthy_service_before_the_deadline_is_waited_out()
    {
        FreshApi();
        _cli.TlsOk = true;
        _cli.Docker.ServerStates.Enqueue(new() { ["orvano"] = ("running", "starting"), ["caddy"] = ("missing", "") });
        _cli.Docker.ServerStates.Enqueue(new() { ["orvano"] = ("running", "unhealthy"), ["caddy"] = ("missing", "") });
        _cli.Docker.ServerStates.Enqueue(new() { ["caddy"] = ("running", "starting") });
        _cli.Docker.ServerStates.Enqueue([]);

        var code = await RunAsync(Flags("--no-smtp"));

        Assert.Equal(0, code);
        Assert.Contains(ServerStack.HealthPoll, _cli.Waits);
    }

    [Fact]
    public async Task A_stopped_service_fails_the_start()
    {
        FreshApi();
        _cli.Docker.ServerStates.Enqueue(new() { ["postgres"] = ("exited", "") });

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Equal("cli.server_start_failed", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("postgres stopped", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        Assert.Contains("logs", (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
    }

    // Spec 0101, AC-13: the one shot service that gives Caddy its volumes ends on purpose, but only a good end counts.
    [Fact]
    public async Task A_one_shot_service_that_failed_fails_the_start()
    {
        FreshApi();
        _cli.Docker.VolumesExitCode = 1;

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("caddy-volumes stopped", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("could not find an available, non-overlapping IPv6 address pool among the defaults to assign to the network")]
    public async Task A_fresh_install_turns_ipv6_off_only_where_docker_refuses_it(string? refused)
    {
        FreshApi();
        _cli.TlsOk = true;
        _cli.Docker.Ipv6Error = refused;

        Assert.Equal(0, await RunAsync(Flags("--no-smtp")));

        var env = ServerEnv.Read(await File.ReadAllTextAsync(Path.Combine(Dir, ".env"), TestContext.Current.CancellationToken));
        Assert.Equal(refused is null ? null : "false", env.GetValueOrDefault("ORVANO_IPV6"));
        Assert.Equal(refused is not null, _cli.Error.Contains("ORVANO_IPV6=false", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_deadline_fails_the_start_naming_the_services()
    {
        FreshApi();
        _cli.Docker.ServerStates.Enqueue(new() { ["orvano"] = ("running", "unhealthy"), ["caddy"] = ("missing", "") });

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("caddy and orvano were not healthy within 600 seconds", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_deadline_keeps_the_error_of_a_failed_up()
    {
        FreshApi();
        _cli.Docker.UpError = "Error response from daemon: Bind for 0.0.0.0:443 failed: port is already allocated";
        _cli.Docker.ServerStates.Enqueue(new() { ["caddy"] = ("missing", "") });

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Failed, code);
        var detail = (string?)_cli.ErrorJson["error"]!["detail"];
        Assert.Contains("caddy was not healthy within 600 seconds", detail, StringComparison.Ordinal);
        Assert.Contains("port is already allocated", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_pull_names_the_tag_and_hides_secrets_in_composes_output()
    {
        _cli.Docker.On("pull --policy missing", _ =>
            new ProcessResult(1, "", $"Error response from daemon: denied for POSTGRES_PASSWORD={Env["POSTGRES_PASSWORD"]}\n"));

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Unavailable, code);
        Assert.Equal("cli.server_images_unavailable", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("1.2.3", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        Assert.Contains("[redacted]", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        AssertNoSecretLeaked();
    }

    [Fact]
    public async Task Composes_passed_through_output_is_redacted()
    {
        FreshApi();
        _cli.TlsOk = true;
        _cli.Docker.On("pull --policy missing", _ => new ProcessResult(0, "", $"pulling with {Env["ORVANO_MASTER_KEY"]} and {Env["ORVANO_EXECUTOR_TOKEN"]}\n"));

        var code = await RunAsync(Flags("--no-smtp"));

        Assert.Equal(0, code);
        Assert.Contains("pulling with [redacted] and [redacted]", _cli.Error, StringComparison.Ordinal);
        AssertNoSecretLeaked();
    }

    // ---- Running it again (AC-16) -----------------------------------------------------------------------------------

    private void ExistingFolder(string domain = "orvano.example.com", bool setupToken = true)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(EnvPath, $"""
            # mine
            ORVANO_VERSION=0.3.0
            POSTGRES_PASSWORD=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa1
            ORVANO_MASTER_KEY=bWFzdGVyLWtleS1tYXN0ZXIta2V5LW1hc3Rlci1rZXk=
            ORVANO_EXECUTOR_TOKEN=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb2
            {(setupToken ? "ORVANO_SETUP_TOKEN=0123456789ABCDEFGHJKMNPQRSTVWXYZ" : "")}
            ORVANO_DOMAIN={domain}
            ORVANO_BACKUP_PATH={Path.Combine(Dir, "backups")}

            """);
    }

    [Fact]
    public async Task A_rerun_on_a_claimed_instance_changes_nothing_and_reads_no_password()
    {
        ExistingFolder();
        File.WriteAllBytes(Path.Combine(Dir, "compose.yaml"), "edited"u8.ToArray());
        var before = File.ReadAllText(EnvPath);
        FreshApi(claimed: true);
        _cli.TlsOk = true;
        _cli.BusyBinds.Add((80, false));
        _cli.Docker.ServerLeftovers = true;

        var code = await RunAsync("server", "init", "--dir", Dir, "--admin-password-file", Path.Combine(_cli.Work, "missing"), "--json");

        Assert.Equal(0, code);
        Assert.Equal(before, File.ReadAllText(EnvPath));
        Assert.Equal("edited", File.ReadAllText(Path.Combine(Dir, "compose.yaml")));
        Assert.Equal(ServerAssets.Caddyfile, File.ReadAllBytes(Path.Combine(Dir, "Caddyfile")));
        var result = _cli.OutJson;
        Assert.False((bool)result["claimed"]!);
        Assert.True((bool)result["already_claimed"]!);
        Assert.Equal("unchanged", (string?)result["smtp"]);
        Assert.Equal("0.3.0", (string?)result["version"]);
        Assert.Contains(result["warnings"]!.AsArray(), w => ((string)w!).Contains("orvano server upgrade", StringComparison.Ordinal));
        Assert.Empty(_cli.Api.To(HttpMethod.Post, "/v1/setup/claim"));
        AssertNoSecretLeaked();
    }

    /// <summary>Spec 0095, AC-15: what init puts back is its own again; a changed file stays the owner's for the next upgrade.</summary>
    [Theory]
    [InlineData("Caddyfile", "compose.yaml")]
    [InlineData("compose.yaml", "Caddyfile")]
    public async Task A_rerun_that_puts_a_file_back_still_knows_the_other_was_changed(string deleted, string changed)
    {
        FreshApi();
        Assert.Equal(0, await RunAsync([.. Flags("--no-smtp"), "--json"]));
        var folder = new ServerFolder(_cli.Host(TextWriter.Null, TextWriter.Null), Dir);
        var before = UpgradeFiles.ReadRelease(folder);
        File.Delete(Path.Combine(Dir, deleted));
        await File.AppendAllTextAsync(Path.Combine(Dir, changed), "# mine\n", TestContext.Current.CancellationToken);

        Assert.Equal(0, await RunAsync([.. Flags("--no-smtp"), "--json"]));

        Assert.True(File.Exists(Path.Combine(Dir, deleted)));
        Assert.Equal(before, UpgradeFiles.ReadRelease(folder));
        Assert.Equal([changed], UpgradeFiles.LocalChanges(folder));
    }

    [Fact]
    public async Task A_rerun_with_another_domain_is_refused()
    {
        ExistingFolder();

        var code = await RunAsync("server", "init", "--dir", Dir, "--domain", "other.example.com", "--json");

        Assert.Equal(ExitCodes.Conflict, code);
        Assert.Equal("cli.server_already_initialized", (string?)_cli.ErrorJson["error"]!["code"]);
    }

    [Fact]
    public async Task A_rerun_on_an_unclaimed_instance_claims_it()
    {
        ExistingFolder();
        FreshApi();
        _cli.TlsOk = true;

        var code = await RunAsync("server", "init", "--dir", Dir, "--admin-email", "ada@example.com", "--admin-password-file", PasswordFile, "--no-smtp", "--json");

        Assert.Equal(0, code);
        Assert.True((bool)_cli.OutJson["claimed"]!);
        Assert.Equal("0123456789ABCDEFGHJKMNPQRSTVWXYZ", (string?)Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/setup/claim")).Json!["setup_token"]);
        AssertNoSecretLeaked("0123456789ABCDEFGHJKMNPQRSTVWXYZ");
    }

    [Fact]
    public async Task A_rerun_without_a_setup_token_points_at_first_run()
    {
        ExistingFolder(setupToken: false);
        FreshApi();

        var code = await RunAsync("server", "init", "--dir", Dir, "--json");

        Assert.Equal(ExitCodes.Conflict, code);
        Assert.Equal("cli.server_claim_needs_token", (string?)_cli.ErrorJson["error"]!["code"]);
    }

    [Fact]
    public async Task A_second_run_waits_for_the_lock()
    {
        Directory.CreateDirectory(Dir);
        using var held = new FileStream(Path.Combine(Dir, ".init.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var code = await RunAsync([.. Flags("--no-smtp"), "--json"]);

        Assert.Equal(ExitCodes.Conflict, code);
        Assert.Equal("cli.server_busy", (string?)_cli.ErrorJson["error"]!["code"]);
    }

    // ---- Dry run (AC-17) --------------------------------------------------------------------------------------------

    // ---- The console's own domain (spec 0105) ------------------------------------------------------------------------

    // covers: spec 0105, AC-16
    [Fact]
    public async Task A_console_domain_is_written_checked_and_named_where_people_sign_in()
    {
        FreshApi();
        _cli.TlsOk = true;

        var code = await RunAsync(Flags("--no-smtp", "--console-domain", "Console.Example.com"));

        Assert.Equal(0, code);
        Assert.Equal("orvano.example.com", Env["ORVANO_DOMAIN"]);
        Assert.Equal("console.example.com", Env["ORVANO_CONSOLE_DOMAIN"]);
        Assert.DoesNotContain("ORVANO_CONSOLE_URL", Env.Keys);
        Assert.Contains("Orvano is running at https://console.example.com/console/", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("API:     https://orvano.example.com", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Sign in at https://console.example.com/console/ as ada@example.com.", _cli.Out, StringComparison.Ordinal);
        // The CLI keeps the API address, the one that never changes.
        Assert.Contains("orvano login --url https://orvano.example.com", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("orvano.example.com has no A or AAAA record yet", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("console.example.com has no A or AAAA record yet", _cli.Out, StringComparison.Ordinal);
        Assert.Equal("localhost", Assert.Single(_cli.Api.To(HttpMethod.Post, "/v1/setup/claim")).Header("Host"));
        AssertNoSecretLeaked();
    }

    // covers: spec 0105, AC-16
    [Theory]
    [InlineData(null, null, "ok")]
    [InlineData("console.example.com", null, "pending")]
    [InlineData("orvano.example.com", null, "pending")]
    [InlineData("console.example.com", "localhost", "pending")]
    [InlineData(null, "localhost", "ok")]
    public async Task Https_is_pending_while_either_name_is(string? waiting, string? domain, string https)
    {
        FreshApi();
        _cli.TlsOk = true;
        _cli.TlsPending = waiting;

        var code = await RunAsync("server", "init", "--dir", Dir, "--domain", domain ?? "orvano.example.com", "--console-domain", "console.example.com",
            "--admin-email", "ada@example.com", "--admin-password-file", PasswordFile, "--no-smtp", "--json");

        Assert.Equal(0, code);
        Assert.Equal(https, (string?)_cli.OutJson["https"]);
        Assert.Equal("console.example.com", (string?)_cli.OutJson["console_domain"]);
        Assert.Equal("https://console.example.com/console/", (string?)_cli.OutJson["url"]);
        var warnings = _cli.OutJson["warnings"]!.AsArray().Select(w => (string)w!).Where(w => w.StartsWith("HTTPS for", StringComparison.Ordinal)).ToList();
        Assert.Equal(waiting is null ? [] : [waiting], warnings.Select(w => w.Split(' ')[2]));
    }

    // covers: spec 0105, AC-16
    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("https://console.example.com")]
    [InlineData("orvano.example.com")]
    [InlineData("sites.orvano.example.com")]
    [InlineData("console.sites.orvano.example.com")]
    public async Task A_bad_console_domain_is_a_usage_error_and_writes_nothing(string console)
    {
        var code = await RunAsync([.. Flags("--no-smtp", "--console-domain", console), "--json"]);

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Equal("cli.usage", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.False(Directory.Exists(Dir));
    }

    // covers: spec 0105, AC-16
    [Fact]
    public async Task A_dry_run_names_the_console_domain()
    {
        var code = await RunAsync([.. Flags("--no-smtp", "--console-domain", "console.example.com"), "--dry-run", "--json"]);

        Assert.Equal(0, code);
        Assert.Equal("console.example.com", (string?)_cli.OutJson["console_domain"]);
        Assert.False(Directory.Exists(Dir));
    }

    // covers: spec 0105, AC-17
    [Theory]
    [InlineData("ORVANO_CONSOLE_DOMAIN=console.example.com", "https://console.example.com/console/")]
    [InlineData("ORVANO_CONSOLE_DOMAIN=console.example.com\nORVANO_CONSOLE_URL=https://console.example.com:8443", "https://console.example.com:8443/console/")]
    [InlineData("ORVANO_CONSOLE_URL=https://console.example.com", "https://console.example.com/console/")]
    [InlineData("ORVANO_CONSOLE_DOMAIN=", "https://orvano.example.com/console/")]
    public async Task A_rerun_reads_the_console_domain_from_env_and_leaves_the_file_alone(string setting, string url)
    {
        ExistingFolder();
        File.AppendAllText(EnvPath, setting + "\n");
        var before = File.ReadAllText(EnvPath);
        FreshApi(claimed: true);
        _cli.TlsOk = true;

        var code = await RunAsync("server", "init", "--dir", Dir, "--json");

        Assert.Equal(0, code);
        Assert.Equal(before, File.ReadAllText(EnvPath));
        Assert.Equal(url, (string?)_cli.OutJson["url"]);
        Assert.Equal(setting.StartsWith("ORVANO_CONSOLE_DOMAIN=c", StringComparison.Ordinal) ? "console.example.com" : null, (string?)_cli.OutJson["console_domain"]);
        Assert.Contains(_cli.Docker.Lines, line => line.EndsWith("up --detach --remove-orphans", StringComparison.Ordinal));
    }

    // covers: spec 0105, AC-17
    [Theory]
    [InlineData("", "console.example.com", "cli.server_console_domain", "ORVANO_CONSOLE_DOMAIN=console.example.com")]
    [InlineData("ORVANO_CONSOLE_DOMAIN=old.example.com", "console.example.com", "cli.server_console_domain", "ORVANO_CONSOLE_DOMAIN=console.example.com")]
    [InlineData("ORVANO_CONSOLE_DOMAIN=console.example.com\nORVANO_CONSOLE_URL=https://other.example.com", null, "cli.server_console_domain", "ORVANO_CONSOLE_URL")]
    [InlineData("ORVANO_CONSOLE_DOMAIN=https://console.example.com", null, "cli.server_console_domain", "no https://")]
    [InlineData("ORVANO_CONSOLE_DOMAIN=console.example.com/console", null, "cli.server_console_domain", "no path")]
    [InlineData("ORVANO_CONSOLE_URL=console.example.com", null, "cli.server_console_domain", "https:// and a host")]
    [InlineData("ORVANO_CONSOLE_DOMAIN=orvano.example.com", null, "cli.usage", "another name")]
    [InlineData("ORVANO_SITES_DOMAIN=apps.example.com\nORVANO_CONSOLE_DOMAIN=console.apps.example.com", null, "cli.usage", "another name")]
    public async Task A_rerun_stops_before_the_restart_when_the_console_domain_cannot_work(string settings, string? flag, string error, string hint)
    {
        ExistingFolder();
        File.AppendAllText(EnvPath, settings + "\n");

        var code = await RunAsync(["server", "init", "--dir", Dir, "--json", .. flag is null ? Array.Empty<string>() : ["--console-domain", flag]]);

        Assert.NotEqual(0, code);
        Assert.Equal(error, (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains(hint, (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain(_cli.Docker.Lines, line => line.EndsWith("up --detach --remove-orphans", StringComparison.Ordinal));
    }

    // covers: spec 0105, AC-17
    [Theory]
    [InlineData("compose.yaml")]
    [InlineData("Caddyfile")]
    public async Task A_rerun_on_files_from_before_the_setting_says_to_upgrade_first(string old)
    {
        ExistingFolder();
        File.AppendAllText(EnvPath, "ORVANO_CONSOLE_DOMAIN=console.example.com\n");
        File.WriteAllText(Path.Combine(Dir, old), "from an older release\n");

        var code = await RunAsync("server", "init", "--dir", Dir, "--json");

        Assert.Equal(ExitCodes.Conflict, code);
        Assert.Equal("cli.server_console_domain", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("orvano server upgrade", (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain(_cli.Docker.Lines, line => line.EndsWith("up --detach --remove-orphans", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_dry_run_prints_the_plan_and_changes_nothing()
    {
        var code = await RunAsync([.. Flags("--no-smtp"), "--dry-run", "--json"]);

        Assert.Equal(0, code);
        Assert.False(Directory.Exists(Dir));
        Assert.Empty(_cli.Api.Requests);
        Assert.DoesNotContain(_cli.Docker.Lines, line => line.StartsWith("compose", StringComparison.Ordinal) && line != "compose version --short");
        var plan = _cli.OutJson;
        Assert.True((bool)plan["dry_run"]!);
        Assert.Equal("orvano.example.com", (string?)plan["domain"]);
        Assert.Equal(["POSTGRES_PASSWORD", "ORVANO_MASTER_KEY", "ORVANO_EXECUTOR_TOKEN", "ORVANO_SETUP_TOKEN"], plan["generated"]!.AsArray().Select(n => (string)n!));
        Assert.Contains(plan["files"]!.AsArray(), f => (string?)f!["path"] == EnvPath && (string?)f["mode"] == "0600");
        Assert.Contains(plan["commands"]!.AsArray(), c => ((string)c!).EndsWith("pull --policy missing", StringComparison.Ordinal));
        AssertNoSecretLeaked();
    }

    [Fact]
    public async Task The_command_is_pinned()
    {
        // cli/commands.yaml lists operations only, and server init has none of its own, so the command is pinned here.
        var root = Cli.Build(_cli.Host(TextWriter.Null, TextWriter.Null));
        var server = Assert.Single(root.Subcommands, c => c.Name == "server");
        var init = Assert.Single(server.Subcommands, c => c.Name == "init");
        Assert.Equal(
            ["--admin-email", "--admin-name", "--admin-password-file", "--console-domain", "--dir", "--domain", "--image-tag", "--no-smtp", "--organization", "--smtp-from",
             "--smtp-from-name", "--smtp-host", "--smtp-password-file", "--smtp-port", "--smtp-security", "--smtp-username"],
            init.Options.Select(o => o.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(init.Options, o => o.Name.Contains("password", StringComparison.Ordinal) && !o.Name.EndsWith("-file", StringComparison.Ordinal));
    }
}
