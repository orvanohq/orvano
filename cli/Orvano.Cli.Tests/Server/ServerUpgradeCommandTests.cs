using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Server;
using Orvano.Cli.Core;
using Orvano.Cli.Tests.Support;
using Orvano.Wire.Ids;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests.Server;

/// <summary>
/// <c>orvano server upgrade</c>, <c>rollback</c> and <c>status</c> (spec 0095, AC-11 to AC-17) over a fake <c>docker</c>:
/// the checks and refusals, the order of the steps, the swap, the automatic rollback, the resume, the record and the
/// redaction.
/// </summary>
public sealed partial class ServerUpgradeCommandTests : IDisposable
{
    private const string MasterKey = "bWFzdGVyLWtleS1tYXN0ZXIta2V5LW1hc3Rlci1rZXk=";
    private const string PostgresPassword = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa1";
    private const string OldCompose = "services: {} # 0.3.0\n";
    private const string OldCaddy = "# Caddyfile 0.3.0\n";

    private static readonly string Backup = BackupId.New().ToString();
    private static readonly string Safety = BackupId.New().ToString();

    private readonly TestCli _cli = new();

    private bool _ready = true;

    public ServerUpgradeCommandTests()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(Path.Combine(Dir, ".env"), $"""
            # Orvano settings
            ORVANO_VERSION=0.3.0
            POSTGRES_PASSWORD={PostgresPassword}
            ORVANO_MASTER_KEY={MasterKey}
            ORVANO_DOMAIN=orvano.example.com
            ORVANO_BACKUP_PATH={Path.Combine(Dir, "backups")}

            """);
        File.WriteAllText(Path.Combine(Dir, "compose.yaml"), OldCompose);
        File.WriteAllText(Path.Combine(Dir, "Caddyfile"), OldCaddy);
        UpgradeFiles.WriteRelease(new ServerFolder(_cli.Host(TextWriter.Null, TextWriter.Null), Dir), "0.3.0");
        _cli.CliVersion = "0.4.0";
        _cli.Docker.Containers = _cli.Docker.Running = true;
        _cli.Api.On(HttpMethod.Get, "/readyz", _ => _ready ? Json(200, """{"status":"Healthy"}""") : Json(503, """{"status":"Unhealthy"}"""));
    }

    public void Dispose() => _cli.Dispose();

    private string Dir => Path.Combine(_cli.Work, "srv", "orvano");

    private string Staged => Path.Combine(Dir, ".upgrade", "0.4.0");

    private Task<int> RunAsync(params string[] args) => _cli.RunAsync([.. args, "--dir", Dir]);

    private List<string> Lines => [.. _cli.Docker.Lines];

    private string Env => File.ReadAllText(Path.Combine(Dir, ".env"));

    private JsonNode Record => JsonNode.Parse(File.ReadAllText(Path.Combine(Dir, "upgrade.json")))!;

    private static string Prefix(string dir, string? compose = null, string? extraEnv = null) =>
        $"compose --project-name orvano --project-directory {dir} --file {compose ?? $"{dir}/compose.yaml"} --env-file {dir}/.env{(extraEnv is null ? "" : $" --env-file {extraEnv}")}";

    private string StagedPrefix => Prefix(Dir, $"{Staged}/compose.yaml", $"{Staged}/upgrade.env");

    private int IndexOf(string contains) => Lines.FindIndex(line => line.Contains(contains, StringComparison.Ordinal));

    private void ScriptStatus(string state = "pending", long workFree = 50_000_000_000, string minimum = "0.0.0", bool restoreUnfinished = false, bool running = false) =>
        _cli.Docker.On("instance status", 0, "{\"result\":" + new JsonObject
        {
            ["orvano_version"] = "0.4.0",
            ["minimum_upgrade_from"] = minimum,
            ["database"] = new JsonObject { ["reachable"] = true, ["server_version"] = "17.2" },
            ["migrations"] = new JsonObject
            {
                ["state"] = state,
                ["schemas"] = new JsonArray(new JsonObject
                {
                    ["schema"] = "backups",
                    ["applied"] = 1,
                    ["pending"] = 1,
                    ["unknown"] = state == "baseline_changed" ? 1 : 0,
                    ["unknown_ids"] = new JsonArray(),
                }),
            },
            ["claimed"] = true,
            ["restore_unfinished"] = restoreUnfinished,
            ["backups"] = new JsonObject { ["enabled"] = true, ["running"] = running, ["last_succeeded"] = null, ["last_failed"] = null },
            ["disk"] = new JsonObject { ["work_free_bytes"] = workFree, ["work_needed_bytes"] = 2_000_000_000L, ["target_free_bytes"] = 50_000_000_000L, ["estimate_bytes"] = 1000L },
        }.ToJsonString() + "}\n");

    private void ScriptBackup() =>
        _cli.Docker.On("backup create", 0, $$$"""
            {"stage":"database"}
            {"result":{"backup_id":"{{{Backup}}}","status":"succeeded","total_bytes":2048,"expires_at":"2026-12-22T12:00:00Z"}}

            """);

    private void ScriptMigrate(int applied = 3) =>
        _cli.Docker.On("instance migrate", 0, $$$"""
            {"stage":"lock"}
            {"stage":"migrate"}
            {"stage":"record"}
            {"result":{"migrations_applied":{{{applied}}},"state":"up_to_date","schemas":[]}}

            """);

    private void ScriptRestore(string? safety = null) =>
        _cli.Docker.On("backup restore bkp_", 0, $$$"""
            {"stage":"restore_dump"}
            {"result":{"backup_id":"{{{Backup}}}","safety_backup_id":{{{(safety is null ? "null" : $"\"{safety}\"")}}},"backup_version":"0.3.0","orvano_version":"0.3.0"}}

            """);

    private void ScriptVerify() =>
        _cli.Docker.On("backup verify", 0, $$$"""
            {"stage":"verify"}
            {"result":{"backup_id":"{{{Backup}}}","kind":"pre_upgrade","created_at":"2026-12-08T11:00:00Z","orvano_version":"0.3.0","total_bytes":2048}}

            """);

    private void AssertNoSecretLeaked()
    {
        var arguments = string.Join('\n', Lines);
        foreach (var secret in new[] { MasterKey, PostgresPassword })
        {
            Assert.DoesNotContain(secret, _cli.Out, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, _cli.Error, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, arguments, StringComparison.Ordinal);
        }
    }

    private async Task UpgradeAsync()
    {
        ScriptStatus();
        ScriptBackup();
        ScriptMigrate();
        Assert.Equal(0, await RunAsync("server", "upgrade", "--yes", "--json"));
        _cli.Docker.Runs.Clear();
    }

    // ---- orvano server upgrade: the way forward ------------------------------------------------------------------

    [Fact]
    public async Task Upgrade_backs_up_swaps_migrates_and_starts_in_order()
    {
        ScriptStatus();
        ScriptBackup();
        ScriptMigrate();

        var code = await RunAsync("server", "upgrade", "--yes", "--json");

        Assert.Equal(0, code);
        Assert.Equal("0.3.0", (string?)_cli.OutJson["from_version"]);
        Assert.Equal("0.4.0", (string?)_cli.OutJson["to_version"]);
        Assert.Equal(Backup, (string?)_cli.OutJson["backup_id"]);
        Assert.Equal("2026-12-22T12:00:00Z", (string?)_cli.OutJson["backup_expires_at"]);
        Assert.Equal(3, (int)_cli.OutJson["migrations_applied"]!);
        Assert.Contains("orvano server rollback", (string?)_cli.OutJson["rollback_command"], StringComparison.Ordinal);

        // The new images and the status come from the staged files; the backup from the old ones, with dependencies.
        var pull = IndexOf($"{StagedPrefix} pull --policy missing");
        var status = IndexOf($"{StagedPrefix} run --rm --no-deps -T --entrypoint dotnet orvano Orvano.Host.dll instance status --json");
        var stop = IndexOf($"{Prefix(Dir)} stop orvano");
        var backup = IndexOf($"{Prefix(Dir)} run --rm -T --entrypoint dotnet orvano Orvano.Host.dll backup create --kind pre_upgrade");
        var migrate = IndexOf($"{Prefix(Dir)} run --rm --no-deps -T --name orvano-upgrade-migrate-");
        var up = IndexOf($"{Prefix(Dir)} up --detach --remove-orphans");
        Assert.True(pull >= 0 && pull < status && status < stop && stop < backup && backup < migrate && migrate < up, string.Join('\n', Lines));
        Assert.Contains($"instance migrate --from 0.3.0 --backup {Backup}", Lines[migrate], StringComparison.Ordinal);

        // The swap: the new files, the pin, the old files kept, the release record; the staging folder gone.
        Assert.Contains("ORVANO_VERSION=0.4.0\n", Env, StringComparison.Ordinal);
        Assert.DoesNotContain("ORVANO_VERSION=0.3.0", Env, StringComparison.Ordinal);
        Assert.Contains($"POSTGRES_PASSWORD={PostgresPassword}\n", Env, StringComparison.Ordinal);
        Assert.Equal(ServerAssets.Compose, File.ReadAllBytes(Path.Combine(Dir, "compose.yaml")));
        Assert.Equal(ServerAssets.Caddyfile, File.ReadAllBytes(Path.Combine(Dir, "Caddyfile")));
        Assert.Equal(OldCompose, File.ReadAllText(Path.Combine(Dir, "previous", "0.3.0", "compose.yaml")));
        Assert.Equal(OldCaddy, File.ReadAllText(Path.Combine(Dir, "previous", "0.3.0", "Caddyfile")));
        Assert.False(Directory.Exists(Path.Combine(Dir, ".upgrade")));
        var release = JsonNode.Parse(File.ReadAllText(Path.Combine(Dir, ".orvano-release.json")))!;
        Assert.Equal("0.4.0", (string?)release["version"]);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(ServerFolder.SecretMode, File.GetUnixFileMode(Path.Combine(Dir, ".env")));
            Assert.Equal(ServerFolder.SecretMode, File.GetUnixFileMode(Path.Combine(Dir, "upgrade.json")));
        }

        Assert.Equal("succeeded", (string?)Record["status"]);
        Assert.Equal("started", (string?)Record["stage"]);
        Assert.Equal(Backup, (string?)Record["backup_id"]);
        Assert.Equal("0.3.0", (string?)Record["from_version"]);
        AssertNoSecretLeaked();
    }

    // ---- Spec 0102, AC-9: the owner's compose.override.yaml ---------------------------------------------------------

    private const string Mine = """
        {"Service":"prometheus","State":"running","Health":"","Image":"prom/prometheus:v3","RunningFor":"2 hours ago","ExitCode":0}
        {"Service":"my-job","State":"exited","Health":"","Image":"busybox:1","RunningFor":"2 hours ago","ExitCode":1}

        """;

    private string Override(string name = "compose.override.yaml")
    {
        var path = Path.Combine(Dir, name);
        File.WriteAllText(path, "services: {} # mine\n");
        return path;
    }

    private void ScriptOwnServices()
    {
        var stack = string.Concat(ServerStack.Services.Select(name =>
            $$"""{"Service":"{{name}}","State":"running","Health":"healthy","Image":"ghcr.io/orvanohq/{{name}}:{{(Env.Contains("=0.4.0\n", StringComparison.Ordinal) ? "0.4.0" : "0.3.0")}}","RunningFor":"2 hours ago","ExitCode":0}""" + "\n"));
        _cli.Docker.On("ps --all --format json", 0, stack + Mine);
    }

    [Fact]
    public async Task Every_step_of_an_upgrade_reads_the_override_and_keeps_its_services()
    {
        ScriptStatus();
        ScriptBackup();
        ScriptMigrate();
        ScriptOwnServices();
        var own = Override();

        Assert.Equal(0, await RunAsync("server", "upgrade", "--yes", "--json"));

        var compose = Lines.Where(line => line.StartsWith("compose --project-name orvano ", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(compose);
        Assert.All(compose, line => Assert.Contains($"compose.yaml --file {own} --env-file ", line, StringComparison.Ordinal));
        // Checked against the staged files, before the first pull.
        var check = IndexOf($"--file {Staged}/compose.yaml --file {own} --env-file {Dir}/.env --env-file {Staged}/upgrade.env config --quiet");
        Assert.True(check >= 0 && check < IndexOf(" pull --policy missing"), string.Join('\n', Lines));
        Assert.Equal("services: {} # mine\n", File.ReadAllText(own));
        Assert.False(File.Exists(Path.Combine(Dir, "previous", "0.3.0", "compose.override.yaml")));
    }

    [Fact]
    public async Task An_override_that_does_not_fit_the_new_version_blocks_the_upgrade_before_anything_changes()
    {
        ScriptStatus();
        Override();
        _cli.Docker.On($"--env-file {Staged}/upgrade.env config --quiet", 1, error: $"service \"mine\" depends on undefined service {PostgresPassword}\n");

        Assert.Equal(ExitCodes.Conflict, await RunAsync("server", "upgrade", "--yes", "--json"));

        Assert.Equal("cli.upgrade_blocked", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("override_invalid", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        Assert.Contains("depends on undefined service", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        Assert.DoesNotContain(Lines, line => line.Contains(" pull ", StringComparison.Ordinal) || line.Contains(" stop ", StringComparison.Ordinal));
        Assert.Equal(OldCompose, File.ReadAllText(Path.Combine(Dir, "compose.yaml")));
        Assert.False(File.Exists(Path.Combine(Dir, "upgrade.json")));
        AssertNoSecretLeaked();
    }

    [Fact]
    public async Task An_override_that_does_not_fit_the_running_version_blocks_the_upgrade_since_a_rollback_would_need_it()
    {
        ScriptStatus();
        Override();
        _cli.Docker.On($"--env-file {Dir}/.env config --quiet", 1, error: "service docker-guard has neither an image nor a build context specified\n");

        Assert.Equal(ExitCodes.Conflict, await RunAsync("server", "upgrade", "--yes", "--json"));

        var detail = (string?)_cli.ErrorJson["error"]!["detail"];
        Assert.Contains("override_invalid", detail, StringComparison.Ordinal);
        Assert.Contains("does not work with the 0.3.0 compose.yaml", detail, StringComparison.Ordinal);
        Assert.DoesNotContain(Lines, line => line.Contains(" pull ", StringComparison.Ordinal) || line.Contains(" stop ", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(Dir, "upgrade.json")));
    }

    [Theory]
    [InlineData("ghcr.io/orvanohq/orvano:0.3.0", true)]
    [InlineData("ghcr.io/orvanohq/orvano-caddy:0.3.0", true)]
    [InlineData("mirror.example:5000/orvano-executor:0.3.0", true)]
    [InlineData("ghcr.io/orvanohq/orvano@sha256:aa", true)]
    [InlineData("mirror.example:5000/orvano:0.4.0", false)]
    [InlineData("ghcr.io/orvanohq/orvano:0.4.0@sha256:aa", false)]
    [InlineData("mine/orvano-caddy:dns", false)]
    [InlineData("prom/prometheus:v3", false)]
    public async Task An_override_that_pins_an_orvano_image_blocks_the_upgrade_that_would_leave_it_running(string image, bool refused)
    {
        ScriptStatus();
        ScriptBackup();
        ScriptMigrate();
        ScriptOwnServices();
        Override();
        _cli.Docker.On($"--env-file {Staged}/upgrade.env config --images", 0, $"postgres:17@sha256:bb\n{image}\n");

        Assert.Equal(refused ? ExitCodes.Conflict : 0, await RunAsync("server", "upgrade", "--yes", "--json"));

        if (refused)
        {
            var detail = (string?)_cli.ErrorJson["error"]!["detail"];
            Assert.Contains("override_invalid", detail, StringComparison.Ordinal);
            Assert.Contains($"it sets the image {image}", detail, StringComparison.Ordinal);
            Assert.DoesNotContain(Lines, line => line.Contains(" pull ", StringComparison.Ordinal) || line.Contains(" stop ", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task An_override_that_does_not_fit_the_old_version_blocks_the_rollback_before_anything_changes()
    {
        await UpgradeAsync();
        Override();
        _cli.Docker.Runs.Clear();
        _cli.Docker.On("config --quiet", 1, error: "no such service\n");

        Assert.Equal(ExitCodes.Conflict, await RunAsync("server", "rollback", "--yes", "--json"));

        Assert.Contains("override_invalid", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        Assert.DoesNotContain(Lines, line => line.Contains(" stop ", StringComparison.Ordinal));
        Assert.Contains("ORVANO_VERSION=0.4.0\n", Env, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_shows_the_overrides_services_and_judges_only_orvanos()
    {
        ScriptStatus("up_to_date");
        ScriptOwnServices();
        Override();

        Assert.Equal(0, await RunAsync("server", "status", "--json"));

        Assert.True((bool)_cli.OutJson["healthy"]!);
        var shown = _cli.OutJson["services"]!.AsArray().Select(s => (string?)s!["service"]).ToList();
        // The old compose.yaml of this test knows no docker-guard.
        Assert.Equal([.. ServerStack.Services.Where(name => name != "docker-guard"), "my-job", "prometheus"], shown);
    }

    [Fact]
    public void The_override_is_the_file_docker_compose_would_take()
    {
        var folder = new ServerFolder(_cli.Host(TextWriter.Null, TextWriter.Null), Dir);
        Assert.Null(folder.OverridePath);
        foreach (var name in ServerFolder.OverrideFiles.Reverse())
        {
            // Compose warns and takes the first of these names when there are several.
            Assert.Equal(Override(name), folder.OverridePath);
        }
    }

    [Fact]
    public async Task Upgrade_to_the_running_version_changes_nothing()
    {
        _cli.CliVersion = "0.3.0";

        var code = await RunAsync("server", "upgrade", "--yes", "--json");

        Assert.Equal(0, code);
        Assert.True((bool)_cli.OutJson["already_running"]!);
        Assert.DoesNotContain(Lines, line => line.Contains(" pull ", StringComparison.Ordinal) || line.Contains(" stop ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Upgrade_refuses_a_downgrade_and_a_development_cli()
    {
        _cli.CliVersion = "0.2.9";
        Assert.Equal(ExitCodes.Invalid, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.Equal("cli.upgrade_downgrade", (string?)_cli.ErrorJson["error"]!["code"]);

        _cli.CliVersion = "0.4.0-dev";
        Assert.Equal(ExitCodes.Usage, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.DoesNotContain(Lines, line => line.Contains(" pull ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Dry_run_prints_the_plan_and_changes_nothing()
    {
        var before = Env;

        var code = await RunAsync("server", "upgrade", "--dry-run", "--json");

        Assert.Equal(0, code);
        Assert.True((bool)_cli.OutJson["dry_run"]!);
        Assert.Contains(_cli.OutJson["commands"]!.AsArray(), c => ((string?)c)!.Contains("backup create --kind pre_upgrade", StringComparison.Ordinal));
        Assert.Equal(before, Env);
        Assert.False(File.Exists(Path.Combine(Dir, "upgrade.json")));
        Assert.False(Directory.Exists(Path.Combine(Dir, ".upgrade")));
        Assert.DoesNotContain(Lines, line => line.Contains(" pull ", StringComparison.Ordinal) || line.Contains(" run ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Upgrade_without_a_terminal_needs_yes()
    {
        ScriptStatus();

        var code = await RunAsync("server", "upgrade", "--json");

        Assert.Equal(ExitCodes.ConfirmationRequired, code);
        Assert.Equal("cli.confirmation_required", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.DoesNotContain(Lines, line => line.Contains(" stop orvano", StringComparison.Ordinal));
        Assert.Contains("ORVANO_VERSION=0.3.0", Env, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(Dir, ".upgrade")));
    }

    [Fact]
    public async Task Upgrade_asks_for_the_typed_word_on_a_terminal()
    {
        ScriptStatus();
        ScriptBackup();
        ScriptMigrate();
        _cli.Terminal = true;
        _cli.Input = "yes\n";

        Assert.Equal(ExitCodes.ConfirmationRequired, await RunAsync("server", "upgrade"));
        Assert.Contains("Type upgrade to go on", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("ORVANO_VERSION=0.3.0", Env, StringComparison.Ordinal);

        _cli.Input = "upgrade\n";
        Assert.Equal(0, await RunAsync("server", "upgrade"));
        Assert.Contains("ORVANO_VERSION=0.4.0", Env, StringComparison.Ordinal);
        Assert.Contains("Orvano is upgraded from 0.3.0 to 0.4.0", _cli.Out, StringComparison.Ordinal);
    }

    // ---- The refusals (AC-11) -----------------------------------------------------------------------------------

    [Fact]
    public async Task Upgrade_refuses_changed_files_unless_told_to_replace_them()
    {
        File.AppendAllText(Path.Combine(Dir, "Caddyfile"), "# my change\n");

        Assert.Equal(ExitCodes.Conflict, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.Equal("cli.upgrade_blocked", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("local_changes", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        Assert.Contains("Caddyfile", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        Assert.DoesNotContain(Lines, line => line.Contains(" pull ", StringComparison.Ordinal));

        ScriptStatus();
        ScriptBackup();
        ScriptMigrate();
        Assert.Equal(0, await RunAsync("server", "upgrade", "--yes", "--replace-local-changes", "--json"));
        Assert.Equal($"{OldCaddy}# my change\n", File.ReadAllText(Path.Combine(Dir, "previous", "0.3.0", "Caddyfile")));
    }

    [Fact]
    public async Task Upgrade_of_a_folder_without_a_release_record_takes_its_files_as_unchanged()
    {
        File.Delete(Path.Combine(Dir, ".orvano-release.json"));
        File.AppendAllText(Path.Combine(Dir, "compose.yaml"), "# hand made\n");
        ScriptStatus();
        ScriptBackup();
        ScriptMigrate();

        Assert.Equal(0, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.True(File.Exists(Path.Combine(Dir, ".orvano-release.json")));
    }

    // Spec 0101, AC-4: Docker decides whether the client network can have IPv6.
    [Theory]
    [InlineData(null, "", null)]
    [InlineData("could not find an available, non-overlapping IPv6 address pool", "", "false")]
    [InlineData("could not find an available, non-overlapping IPv6 address pool", "ORVANO_IPV6=true\n", "true")]
    public async Task Upgrade_turns_ipv6_off_only_where_docker_refuses_it_and_the_env_says_nothing(string? refused, string env, string? expected)
    {
        File.AppendAllText(Path.Combine(Dir, ".env"), env);
        _cli.Docker.Ipv6Error = refused;
        ScriptStatus();
        ScriptBackup();
        ScriptMigrate();

        Assert.Equal(0, await RunAsync("server", "upgrade", "--yes"));

        Assert.Equal(expected, ServerEnv.Read(Env).GetValueOrDefault("ORVANO_IPV6"));
        Assert.Equal(expected == "false", _cli.Error.Contains("ORVANO_IPV6=false", StringComparison.Ordinal));
        Assert.Equal(refused is null, Lines.Contains("network rm orvano-ipv6-check"));
    }

    // Spec 0101: a server from before docker-guard is healthy without it, and the new compose file brings it.
    [Fact]
    public async Task Upgrade_of_a_stack_from_before_docker_guard_does_not_miss_it_and_then_waits_for_it()
    {
        _cli.Docker.ServerStates.Enqueue(new() { ["docker-guard"] = ("missing", "") });
        ScriptStatus();
        ScriptBackup();
        ScriptMigrate();
        _cli.Docker.On(" up --detach --remove-orphans", _ =>
        {
            _cli.Docker.ServerStates.Enqueue(new() { ["docker-guard"] = ("running", "starting") });
            _cli.Docker.ServerStates.Enqueue([]);
            _cli.Docker.Running = true;
            return new ProcessResult(0, "", "");
        });

        Assert.Equal(0, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.Empty(_cli.Docker.ServerStates);
    }

    [Fact]
    public async Task Upgrade_refuses_an_unhealthy_stack_and_a_version_mismatch()
    {
        _cli.Docker.ServerStates.Enqueue(new() { ["postgres"] = ("running", "unhealthy") });
        Assert.Equal(ExitCodes.Conflict, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.Contains("stack_unhealthy", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);

        _cli.Docker.ServerStates.Enqueue(new());
        _cli.Docker.ServerImageTag = "0.2.0";
        Assert.Equal(ExitCodes.Conflict, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.Contains("version_mismatch", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        Assert.DoesNotContain(Lines, line => line.Contains(" pull ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("restore_unfinished", ExitCodes.Conflict)]
    [InlineData("backup_running", ExitCodes.Conflict)]
    [InlineData("low_disk", ExitCodes.Conflict)]
    [InlineData("version_skip", ExitCodes.Invalid)]
    [InlineData("baseline_changed", ExitCodes.Invalid)]
    public async Task Upgrade_refuses_what_the_new_image_reports(string refusal, int exit)
    {
        switch (refusal)
        {
            case "restore_unfinished": ScriptStatus(restoreUnfinished: true); break;
            case "backup_running": ScriptStatus(running: true); break;
            case "low_disk": ScriptStatus(workFree: 1000); break;
            case "version_skip": ScriptStatus(minimum: "0.3.5"); break;
            default: ScriptStatus(state: "baseline_changed"); break;
        }

        var code = await RunAsync("server", "upgrade", "--yes", "--json");

        Assert.Equal(exit, code);
        Assert.Contains(refusal is "version_skip" or "baseline_changed" ? refusal.Split('_')[0] : refusal, _cli.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(Lines, line => line.Contains(" stop orvano", StringComparison.Ordinal));
        Assert.Contains("ORVANO_VERSION=0.3.0", Env, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(Dir, "upgrade.json")));
        Assert.False(Directory.Exists(Path.Combine(Dir, ".upgrade")));
    }

    // ---- Failures and the way back (AC-13) ----------------------------------------------------------------------

    [Fact]
    public async Task A_failed_backup_starts_the_old_version_again_and_changes_nothing()
    {
        ScriptStatus();
        _cli.Docker.On("backup create", 1, """
            {"stage":"database"}
            {"error":{"reason":"target_unwritable","message":"The backup folder cannot be written."}}

            """);

        var code = await RunAsync("server", "upgrade", "--yes", "--json");

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Equal("cli.upgrade_failed", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("target_unwritable", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        Assert.True(IndexOf("up --detach --remove-orphans") > IndexOf("backup create"));
        Assert.DoesNotContain(Lines, line => line.Contains("instance migrate", StringComparison.Ordinal));
        Assert.Contains("ORVANO_VERSION=0.3.0", Env, StringComparison.Ordinal);
        Assert.Equal(OldCompose, File.ReadAllText(Path.Combine(Dir, "compose.yaml")));
        Assert.False(File.Exists(Path.Combine(Dir, "upgrade.json")));
    }

    [Fact]
    public async Task A_failed_migration_rolls_back_on_its_own()
    {
        ScriptStatus();
        ScriptBackup();
        ScriptRestore();
        _cli.Docker.On("instance migrate", 1, """
            {"stage":"migrate"}
            {"error":{"reason":"migration_failed","message":"The migration 20270101_X failed (42P07)."}}

            """);

        var code = await RunAsync("server", "upgrade", "--yes", "--json");

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Equal("cli.upgrade_failed", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("42P07", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        var restore = IndexOf($"backup restore {Backup} --skip-safety-backup");
        Assert.True(restore > IndexOf("instance migrate") && IndexOf("up --detach --remove-orphans") > restore, string.Join('\n', Lines));

        Assert.Contains("ORVANO_VERSION=0.3.0\n", Env, StringComparison.Ordinal);
        Assert.Equal(OldCompose, File.ReadAllText(Path.Combine(Dir, "compose.yaml")));
        Assert.Equal(OldCaddy, File.ReadAllText(Path.Combine(Dir, "Caddyfile")));
        Assert.Equal("rolled_back", (string?)Record["status"]);
        Assert.Equal("migration_failed", (string?)Record["failure_reason"]);
        Assert.NotNull((string?)Record["rolled_back_at"]);
        Assert.Equal("0.3.0", (string?)JsonNode.Parse(File.ReadAllText(Path.Combine(Dir, ".orvano-release.json")))!["version"]);
        AssertNoSecretLeaked();
    }

    [Fact]
    public async Task A_migration_that_runs_past_its_timeout_is_killed_and_rolled_back()
    {
        ScriptStatus();
        ScriptBackup();
        ScriptRestore();
        _cli.Docker.On("instance migrate", _ => throw new OperationCanceledException());

        var code = await RunAsync("server", "upgrade", "--yes", "--migrate-timeout", "1", "--json");

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains(Lines, line => line.StartsWith("rm --force orvano-upgrade-migrate-", StringComparison.Ordinal));
        Assert.Contains("1 minutes", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        Assert.Equal("rolled_back", (string?)Record["status"]);
    }

    [Fact]
    public async Task Ctrl_c_during_the_migrations_removes_their_container_and_a_rerun_migrates_again()
    {
        ScriptStatus();
        ScriptBackup();
        _cli.Docker.On("instance migrate", _ =>
        {
            _cli.Interrupt();
            throw new OperationCanceledException();
        });

        Assert.NotEqual(0, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.Contains(Lines, line => line.StartsWith("rm --force orvano-upgrade-migrate-", StringComparison.Ordinal));
        Assert.Equal("running", (string?)Record["status"]);
        Assert.Equal("swapped", (string?)Record["stage"]);

        // The rerun keeps the backup (orvano stayed stopped) and runs the migrations again.
        _cli.Docker.Runs.Clear();
        _cli.Docker.Running = false;
        ScriptMigrate();
        Assert.True(await RunAsync("server", "upgrade", "--yes", "--json") == 0, _cli.Error);
        Assert.DoesNotContain(Lines, line => line.Contains("backup create", StringComparison.Ordinal));
        Assert.Equal("succeeded", (string?)Record["status"]);
    }

    [Fact]
    public async Task The_automatic_rollback_stops_when_the_old_files_are_gone()
    {
        ScriptStatus();
        ScriptBackup();
        ScriptRestore();
        _cli.Docker.On("instance migrate", _ =>
        {
            Directory.Delete(Path.Combine(Dir, "previous", "0.3.0"), recursive: true);
            return new ProcessResult(1, """{"error":{"reason":"migration_failed","message":"It failed."}}""" + "\n", "");
        });

        Assert.Equal(ExitCodes.Failed, await RunAsync("server", "upgrade", "--yes", "--json"));

        Assert.Equal("cli.rollback_failed", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains(Backup, (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain(Lines, line => line.Contains("backup restore", StringComparison.Ordinal));
        Assert.True(IndexOf("up --detach --remove-orphans") < 0, string.Join('\n', Lines));
        Assert.Equal("rolling_back", (string?)Record["stage"]);
    }

    [Fact]
    public void Saving_the_old_files_keeps_their_folder_even_below_three_newer_ones()
    {
        var folder = new ServerFolder(_cli.Host(TextWriter.Null, TextWriter.Null), Dir);
        foreach (var version in new[] { "0.5.0", "0.6.0", "0.7.0" })
        {
            Directory.CreateDirectory(Path.Combine(Dir, "previous", version));
        }

        UpgradeFiles.SavePrevious(folder, "0.3.0");

        Assert.True(UpgradeFiles.HasPrevious(folder, "0.3.0"));
        Assert.Equal(["0.3.0", "0.6.0", "0.7.0"], Directory.EnumerateDirectories(Path.Combine(Dir, "previous")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task No_rollback_leaves_orvano_stopped_on_the_new_files()
    {
        ScriptStatus();
        ScriptBackup();
        _cli.Docker.On("instance migrate", 1, """{"error":{"reason":"migration_failed","message":"It failed."}}""" + "\n");

        var code = await RunAsync("server", "upgrade", "--yes", "--no-rollback", "--json");

        Assert.Equal(ExitCodes.Failed, code);
        Assert.DoesNotContain(Lines, line => line.Contains("backup restore", StringComparison.Ordinal));
        Assert.True(IndexOf("up --detach --remove-orphans") < 0);
        Assert.Equal("failed", (string?)Record["status"]);
        Assert.Contains("ORVANO_VERSION=0.4.0", Env, StringComparison.Ordinal);
        Assert.Contains("orvano server rollback", (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);

        // The next upgrade is blocked until the server is rolled back.
        Assert.Equal(ExitCodes.Conflict, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.Equal("cli.upgrade_blocked", (string?)_cli.ErrorJson["error"]!["code"]);
    }

    [Fact]
    public async Task A_start_that_fails_is_recorded_and_waited_for_again()
    {
        ScriptStatus();
        ScriptBackup();
        ScriptMigrate();
        _ready = false;

        Assert.Equal(ExitCodes.Failed, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.Equal("start_failed", (string?)Record["status"]);
        Assert.Contains("ORVANO_VERSION=0.4.0", Env, StringComparison.Ordinal);

        _ready = true;
        _cli.Docker.ServerImageTag = "0.4.0";
        _cli.Docker.Runs.Clear();
        Assert.Equal(0, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.Equal("succeeded", (string?)Record["status"]);
        Assert.DoesNotContain(Lines, line => line.Contains("instance migrate", StringComparison.Ordinal));

        // An earlier run applied the migrations, so this one does not claim a count.
        Assert.Null(_cli.OutJson["migrations_applied"]);
    }

    [Fact]
    public async Task An_upgrade_cut_short_after_its_backup_keeps_it_when_orvano_stayed_stopped()
    {
        ScriptStatus();
        ScriptMigrate();
        var folder = new ServerFolder(_cli.Host(TextWriter.Null, TextWriter.Null), Dir);
        UpgradeFiles.WriteRecord(folder, new UpgradeRecord(1, "0.3.0", "0.4.0", Backup, "2026-12-22T12:00:00Z", UpgradeStages.BackedUp, UpgradeStatuses.Running, null, "2026-12-08T11:00:00Z", null, null));
        _cli.Docker.Running = false;

        var code = await RunAsync("server", "upgrade", "--yes", "--json");

        Assert.True(code == 0, _cli.Error);
        Assert.DoesNotContain(Lines, line => line.Contains("backup create", StringComparison.Ordinal));
        Assert.Contains(Lines, line => line.Contains($"instance migrate --from 0.3.0 --backup {Backup}", StringComparison.Ordinal));
        Assert.Equal("succeeded", (string?)Record["status"]);
        Assert.Equal(Backup, (string?)_cli.OutJson["backup_id"]);
    }

    [Fact]
    public async Task An_upgrade_cut_short_while_orvano_ran_again_takes_a_new_backup()
    {
        ScriptStatus();
        ScriptBackup();
        ScriptMigrate();
        var old = BackupId.New().ToString();
        var folder = new ServerFolder(_cli.Host(TextWriter.Null, TextWriter.Null), Dir);
        UpgradeFiles.WriteRecord(folder, new UpgradeRecord(1, "0.3.0", "0.4.0", old, null, UpgradeStages.BackedUp, UpgradeStatuses.Running, null, "2026-12-08T11:00:00Z", null, null));

        Assert.Equal(0, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.Contains(Lines, line => line.Contains("backup create --kind pre_upgrade", StringComparison.Ordinal));
        Assert.Equal(Backup, (string?)Record["backup_id"]);
    }

    [Fact]
    public async Task Init_refuses_while_an_upgrade_runs()
    {
        var folder = new ServerFolder(_cli.Host(TextWriter.Null, TextWriter.Null), Dir);
        UpgradeFiles.WriteRecord(folder, new UpgradeRecord(1, "0.3.0", "0.4.0", Backup, null, UpgradeStages.Swapped, UpgradeStatuses.Running, null, "2026-12-08T11:00:00Z", null, null));
        _cli.CliVersion = "0.3.0";

        var code = await RunAsync("server", "init", "--json");

        Assert.Equal(ExitCodes.Conflict, code);
        Assert.Contains("upgrade_unfinished", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
    }

    // ---- orvano server rollback (AC-16) ------------------------------------------------------------------------

    [Fact]
    public async Task Rollback_restores_the_backup_with_the_old_version()
    {
        await UpgradeAsync();
        _cli.Docker.ServerImageTag = "0.4.0";
        ScriptVerify();
        ScriptRestore(Safety);

        var code = await RunAsync("server", "rollback", "--yes", "--json");

        Assert.Equal(0, code);
        Assert.Equal("0.4.0", (string?)_cli.OutJson["from_version"]);
        Assert.Equal("0.3.0", (string?)_cli.OutJson["to_version"]);
        Assert.Equal(Safety, (string?)_cli.OutJson["safety_backup_id"]);
        var oldStack = Prefix(Dir, $"{Dir}/previous/0.3.0/compose.yaml", $"{Dir}/.upgrade/rollback-0.3.0/upgrade.env");
        var verify = IndexOf($"{oldStack} run --rm --no-deps -T --entrypoint dotnet orvano Orvano.Host.dll backup verify {Backup}");
        var restore = Lines.FindIndex(line => line.StartsWith($"{Prefix(Dir)} run --rm --no-deps -T --name orvano-restore-", StringComparison.Ordinal)
            && line.EndsWith($" --entrypoint dotnet orvano Orvano.Host.dll backup restore {Backup}", StringComparison.Ordinal));
        Assert.True(IndexOf($"{oldStack} pull") >= 0 && verify >= 0 && verify < restore && restore < IndexOf("up --detach --remove-orphans"), string.Join('\n', Lines));
        Assert.DoesNotContain("--skip-safety-backup", Lines[restore], StringComparison.Ordinal);

        Assert.Contains("ORVANO_VERSION=0.3.0\n", Env, StringComparison.Ordinal);
        Assert.Equal(OldCompose, File.ReadAllText(Path.Combine(Dir, "compose.yaml")));
        Assert.Equal("rolled_back", (string?)Record["status"]);
        Assert.False(Directory.Exists(Path.Combine(Dir, ".upgrade")));
        AssertNoSecretLeaked();

        Assert.Equal(ExitCodes.Conflict, await RunAsync("server", "rollback", "--yes", "--json"));
        Assert.Contains("already_rolled_back", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rollback_refuses_without_an_upgrade_and_after_the_backup_expired()
    {
        Assert.Equal(ExitCodes.Conflict, await RunAsync("server", "rollback", "--yes", "--json"));
        Assert.Equal("cli.rollback_unavailable", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("no_upgrade", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);

        await UpgradeAsync();
        _cli.Time.Advance(TimeSpan.FromDays(30));
        Assert.Equal(ExitCodes.Conflict, await RunAsync("server", "rollback", "--yes", "--json"));
        Assert.Contains("backup_expired", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        Assert.DoesNotContain(Lines, line => line.Contains("backup restore", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rollback_without_a_terminal_needs_yes_and_changes_nothing()
    {
        await UpgradeAsync();
        ScriptVerify();

        Assert.Equal(ExitCodes.ConfirmationRequired, await RunAsync("server", "rollback", "--json"));
        Assert.Contains("ORVANO_VERSION=0.4.0", Env, StringComparison.Ordinal);
        Assert.Equal("succeeded", (string?)Record["status"]);
        Assert.DoesNotContain(Lines, line => line.Contains("stop orvano", StringComparison.Ordinal));
    }

    // ---- orvano server status (AC-17) --------------------------------------------------------------------------

    [Fact]
    public async Task Status_reports_a_healthy_server()
    {
        ScriptStatus(state: "up_to_date");

        var code = await RunAsync("server", "status", "--json");

        Assert.Equal(0, code);
        Assert.True((bool)_cli.OutJson["healthy"]!);
        Assert.Equal("0.3.0", (string?)_cli.OutJson["pinned_version"]);
        Assert.Equal("0.4.0", (string?)_cli.OutJson["cli_version"]);
        Assert.Equal(5, _cli.OutJson["services"]!.AsArray().Count);
        Assert.Equal("ghcr.io/orvanohq/orvano:0.3.0", (string?)_cli.OutJson["services"]!.AsArray().Single(s => (string?)s!["service"] == "orvano")!["image"]);
        Assert.Equal("up_to_date", (string?)_cli.OutJson["instance"]!["migrations"]!["state"]);
        Assert.Contains($"{Prefix(Dir)} exec -T orvano dotnet Orvano.Host.dll instance status --json", Lines);
        AssertNoSecretLeaked();
    }

    [Fact]
    public async Task Status_reports_problems_with_exit_9()
    {
        ScriptStatus(state: "up_to_date");
        _cli.Docker.ServerStates.Enqueue(new() { ["orvano-executor"] = ("restarting", "") });

        var code = await RunAsync("server", "status");

        Assert.Equal(ExitCodes.Unavailable, code);
        Assert.Contains("orvano-executor is restarting", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Run sudo orvano server upgrade", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_after_an_upgrade_shows_it_and_the_way_back()
    {
        await UpgradeAsync();
        _cli.Docker.ServerImageTag = "0.4.0";
        ScriptStatus(state: "up_to_date");

        Assert.Equal(0, await RunAsync("server", "status"));
        Assert.Contains("0.3.0 to 0.4.0: succeeded", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Undo it with", _cli.Out, StringComparison.Ordinal);
    }

    // ---- .env and the release record (AC-12, AC-15) -----------------------------------------------------------

    [Fact]
    public void Additions_take_only_new_uncommented_settings_and_generate_secrets()
    {
        const string Template = "ORVANO_VERSION=0.4.0\nORVANO_UPDATE_CHECK=true\nORVANO_DOMAIN=example.com\n# ORVANO_SMTP_HOST=\nORVANO_MASTER_KEY=\nNEW_ONE=x\n";
        const string Env = "ORVANO_VERSION=0.3.0\n# ORVANO_DOMAIN=mine.example\nexport NEW_ONE=y\n";

        var added = UpgradeFiles.Additions(Template, Env);

        Assert.Equal(["ORVANO_UPDATE_CHECK", "ORVANO_MASTER_KEY"], added.Select(a => a.Name));
        Assert.Equal("true", added[0].Value);
        Assert.Equal(44, added[1].Value.Length);
    }

    [Fact]
    public void Rewrite_sets_the_pin_keeps_every_other_line_and_appends_additions()
    {
        const string Env = "# header\r\nORVANO_VERSION=0.3.0\r\nA=1\r\n\r\n# ORVANO_VERSION=old note";

        var text = UpgradeFiles.Rewrite(Env, "0.4.0", [("B", "2")], "Added by orvano server upgrade.");

        Assert.Equal("# header\nORVANO_VERSION=0.4.0\nA=1\n\n# ORVANO_VERSION=old note\n\n# Added by orvano server upgrade.\nB=2\n", text);
        Assert.Equal("A=1\nORVANO_VERSION=0.4.0\n", UpgradeFiles.Rewrite("A=1", "0.4.0", [], null));
    }

    [Theory]
    [InlineData("ghcr.io/orvanohq/orvano:0.4.0", "0.4.0")]
    [InlineData("localhost:5000/orvano:1.0.0-rc.1", "1.0.0-rc.1")]
    [InlineData("localhost:5000/orvano", null)]
    [InlineData("ghcr.io/orvanohq/orvano:0.4.0@sha256:abc", "0.4.0")]
    [InlineData(null, null)]
    public void Image_tag_reads_the_tag_only(string? image, string? tag) => Assert.Equal(tag, ServerUpgrade.ImageTag(image));
}
