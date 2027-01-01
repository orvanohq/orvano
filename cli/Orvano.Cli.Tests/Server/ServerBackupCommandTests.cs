using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Server;
using Orvano.Cli.Core;
using Orvano.Cli.Tests.Support;
using Orvano.Wire.Ids;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests.Server;

/// <summary>
/// <c>orvano server backup</c>, <c>backups</c> and <c>restore</c> (spec 0092, AC-16) over a fake <c>docker</c>: the argument
/// lists, the newest usable pick, the confirmation, the failure with its safety backup and the redaction.
/// </summary>
public sealed class ServerBackupCommandTests : IDisposable
{
    private const string MasterKey = "bWFzdGVyLWtleS1tYXN0ZXIta2V5LW1hc3Rlci1rZXk=";
    private const string PostgresPassword = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa1";
    private const string S3Secret = "s3-secret-access-key-value";

    private static readonly string Older = BackupId.New().ToString();
    private static readonly string Newest = BackupId.New().ToString();
    private static readonly string Unusable = BackupId.New().ToString();
    private static readonly string Safety = BackupId.New().ToString();

    private readonly TestCli _cli = new();

    public ServerBackupCommandTests()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(Path.Combine(Dir, ".env"), $"""
            ORVANO_VERSION=0.3.0
            POSTGRES_PASSWORD={PostgresPassword}
            ORVANO_MASTER_KEY={MasterKey}
            ORVANO_EXECUTOR_TOKEN=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb2
            ORVANO_DOMAIN=orvano.example.com
            ORVANO_BACKUP_PATH={BackupPath}
            ORVANO_BACKUP_S3_SECRET_ACCESS_KEY={S3Secret}

            """);
        _cli.Api.On(HttpMethod.Get, "/readyz", _ => Json(200, """{"status":"Healthy"}"""));
    }

    public void Dispose() => _cli.Dispose();

    private string Dir => Path.Combine(_cli.Work, "srv", "orvano");

    private string BackupPath => Path.Combine(Dir, "backups");

    private string Source => Path.Combine(_cli.Work, "old-backups");

    private Task<int> RunAsync(params string[] args) => _cli.RunAsync([.. args, "--dir", Dir]);

    private List<string> Lines => [.. _cli.Docker.Lines];

    private static string Prefix(string dir) => $"compose --project-name orvano --project-directory {dir} --file {dir}/compose.yaml --env-file {dir}/.env";

    private string RunNoDeps(string command, string? source = null) =>
        $"{Prefix(Dir)} run --rm --no-deps -T {(source is null ? "" : $"--volume {source}:/restore-source:ro ")}--entrypoint dotnet orvano Orvano.Host.dll {command}";

    private static string Entry(string id, string kind, string createdAt, bool usable = true, string? reason = null) =>
        new JsonObject
        {
            ["id"] = id,
            ["kind"] = kind,
            ["created_at"] = createdAt,
            ["orvano_version"] = "0.3.0",
            ["total_bytes"] = 1536,
            ["usable"] = usable,
            ["reason"] = reason,
        }.ToJsonString();

    /// <summary>The image's list: an older usable one, an unusable newest, and the newest usable one, out of order.</summary>
    private void ScriptList() =>
        _cli.Docker.On("backup list", 0, $$$"""
            {"stage":"list"}
            {"result":{"backups":[{{{Entry(Older, "nightly", "2026-12-13T02:00:00Z")}}},{{{Entry(Unusable, "manual", "2026-12-15T09:00:00Z", false, "key_missing")}}},{{{Entry(Newest, "nightly", "2026-12-14T02:00:00Z")}}}]}}

            """);

    private void ScriptVerify(string id) =>
        _cli.Docker.On("backup verify", 0, $$$"""
            {"stage":"verify"}
            {"result":{"backup_id":"{{{id}}}","kind":"nightly","created_at":"2026-12-14T02:00:00Z","orvano_version":"0.3.0","total_bytes":1536}}

            """);

    private void ScriptRestore(string id, string? safety) =>
        _cli.Docker.On("backup restore bkp_", 0, $$$"""
            {"stage":"space"}
            {"stage":"safety_backup"}
            {"stage":"restore_dump"}
            {"stage":"a_new_stage"}
            {"stage":"done"}
            {"result":{"backup_id":"{{{id}}}","safety_backup_id":{{{SafetyJson(safety)}}},"backup_version":"0.3.0","orvano_version":"0.3.1"}}

            """);

    private static string SafetyJson(string? safety) => safety is null ? "null" : $"\"{safety}\"";

    private void AssertNoSecretLeaked()
    {
        var arguments = string.Join('\n', Lines);
        foreach (var secret in new[] { MasterKey, PostgresPassword, S3Secret })
        {
            Assert.DoesNotContain(secret, _cli.Out, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, _cli.Error, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, arguments, StringComparison.Ordinal);
        }
    }

    // ---- orvano server backup --------------------------------------------------------------------------------------

    [Fact]
    public async Task Backup_of_a_running_orvano_runs_create_beside_it_and_makes_the_folder()
    {
        _cli.Docker.Containers = _cli.Docker.Running = true;
        _cli.Docker.On("backup create", 0, $$$"""
            {"stage":"database"}
            {"result":{"backup_id":"{{{Newest}}}","status":"succeeded","total_bytes":123}}

            """);

        var code = await RunAsync("server", "backup", "--json");

        Assert.Equal(0, code);
        Assert.Equal(Newest, (string?)_cli.OutJson["backup_id"]);
        Assert.Equal("succeeded", (string?)_cli.OutJson["status"]);
        Assert.Equal(123, (long)_cli.OutJson["total_bytes"]!);
        // A container of its own reads .env as it is now; nothing else starts and the running one is left alone.
        Assert.Contains(RunNoDeps("backup create --kind manual"), Lines);
        Assert.DoesNotContain(Lines, line => line.Contains(" exec ", StringComparison.Ordinal) || line.Contains(" stop ", StringComparison.Ordinal) || line.Contains(" up ", StringComparison.Ordinal));

        // The folder, 0700, given to the image's user through chown (an argument list), with the scrubbed environment.
        Assert.True(Directory.Exists(BackupPath));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(ServerFolder.FolderMode, File.GetUnixFileMode(BackupPath));
        }

        var chown = Assert.Single(_cli.Docker.Runs, r => r.File == "chown");
        Assert.Equal(["1654:1654", BackupPath], chown.Arguments);
        Assert.All(_cli.Docker.Runs, r => Assert.False(r.KeepVariable!("ORVANO_MASTER_KEY")));
        AssertNoSecretLeaked();
    }

    [Fact]
    public async Task Backup_of_a_stopped_orvano_runs_a_one_off_container_with_its_dependencies()
    {
        _cli.Docker.On("backup create", 0, $$$"""{"result":{"backup_id":"{{{Newest}}}","status":"succeeded","total_bytes":2048}}""" + "\n");

        var code = await RunAsync("server", "backup");

        Assert.Equal(0, code);
        Assert.Contains($"{Prefix(Dir)} run --rm -T --entrypoint dotnet orvano Orvano.Host.dll backup create --kind manual", Lines);
        Assert.Contains($"Backup {Newest} is done (2 KiB).", _cli.Out, StringComparison.Ordinal);
        Assert.Contains($"Location: {BackupPath}", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("one off container", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_backup_exits_by_its_class_with_the_message_redacted()
    {
        _cli.Docker.Containers = _cli.Docker.Running = true;
        _cli.Docker.On("backup create", 1, $$$"""
            {"stage":"database"}
            {"error":{"reason":"target_unavailable","message":"The bucket refused the key {{{S3Secret}}} for {{{MasterKey}}}.","safety_backup_id":null}}

            """, "connection refused with " + PostgresPassword + "\n");

        var code = await RunAsync("server", "backup", "--json");

        Assert.Equal(ExitCodes.Unavailable, code);
        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.backup_target_unavailable", (string?)error["code"]);
        Assert.Contains("[redacted]", (string?)error["detail"], StringComparison.Ordinal);
        Assert.Empty(_cli.Out);
        AssertNoSecretLeaked();
    }

    [Fact]
    public async Task Output_that_is_not_a_result_is_a_failure_naming_the_last_error_line()
    {
        _cli.Docker.Containers = _cli.Docker.Running = true;
        _cli.Docker.On("backup create", 139, "not json\n", $"Unhandled exception with {MasterKey}\nSegmentation fault\n");

        var code = await RunAsync("server", "backup", "--json");

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Equal("cli.backup_failed", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("Segmentation fault", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        AssertNoSecretLeaked();
    }

    [Fact]
    public async Task A_backup_dry_run_runs_nothing()
    {
        _cli.Docker.Containers = _cli.Docker.Running = true;

        var code = await RunAsync("server", "backup", "--dry-run", "--json");

        Assert.Equal(0, code);
        Assert.True((bool)_cli.OutJson["dry_run"]!);
        Assert.Equal($"docker {RunNoDeps("backup create --kind manual")}", (string?)_cli.OutJson["commands"]![0]);
        Assert.DoesNotContain(Lines, line => line.Contains("Orvano.Host.dll", StringComparison.Ordinal));
        Assert.DoesNotContain(_cli.Docker.Runs, r => r.File == "chown");
        Assert.False(Directory.Exists(BackupPath));
    }

    // ---- orvano server backups -------------------------------------------------------------------------------------

    [Fact]
    public async Task Backups_from_a_folder_mount_it_read_only_and_list_newest_first()
    {
        Directory.CreateDirectory(Source);
        _cli.Docker.Containers = _cli.Docker.Running = true;
        ScriptList();

        var code = await RunAsync("server", "backups", "--from", Source, "--json");

        Assert.Equal(0, code);
        Assert.Contains(RunNoDeps("backup list --source /restore-source", Source), Lines);
        Assert.Equal(Source, (string?)_cli.OutJson["location"]);
        Assert.Equal([Unusable, Newest, Older], _cli.OutJson["backups"]!.AsArray().Select(b => (string)b!["id"]!));
        Assert.False((bool)_cli.OutJson["backups"]![0]!["usable"]!);
        Assert.Equal("key_missing", (string?)_cli.OutJson["backups"]![0]!["reason"]);
    }

    [Fact]
    public async Task Backups_as_text_show_the_usable_ones_and_why_the_others_cannot_be_restored()
    {
        Directory.CreateDirectory(BackupPath);
        _cli.Docker.Containers = _cli.Docker.Running = true;
        ScriptList();

        var code = await RunAsync("server", "backups");

        Assert.Equal(0, code);
        Assert.Contains(RunNoDeps("backup list"), Lines);
        var lines = _cli.Out.Split('\n');
        Assert.StartsWith("ID", lines[0], StringComparison.Ordinal);
        Assert.StartsWith(Newest, lines[1], StringComparison.Ordinal);
        Assert.StartsWith(Older, lines[2], StringComparison.Ordinal);
        Assert.Contains("1.5 KiB", lines[1], StringComparison.Ordinal);
        Assert.Contains($"Cannot be restored here: {Unusable}", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("master key", _cli.Out, StringComparison.Ordinal);
        Assert.Contains($"sudo orvano server restore --backup {Newest} --dir {Dir}", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Backups_with_no_folder_yet_run_nothing_and_make_nothing()
    {
        var code = await RunAsync("server", "backups", "--json");

        Assert.Equal(0, code);
        Assert.Empty(_cli.OutJson["backups"]!.AsArray());
        Assert.DoesNotContain(Lines, line => line.Contains("Orvano.Host.dll", StringComparison.Ordinal));
        Assert.False(Directory.Exists(BackupPath));
    }

    // ---- orvano server restore -------------------------------------------------------------------------------------

    [Fact]
    public async Task Restore_picks_the_newest_usable_backup_verifies_it_and_restores_with_orvano_stopped()
    {
        Directory.CreateDirectory(BackupPath);
        _cli.Docker.Containers = _cli.Docker.Running = true;
        ScriptList();
        ScriptVerify(Newest);
        ScriptRestore(Newest, Safety);

        var code = await RunAsync("server", "restore", "--yes");

        Assert.True(code == 0, _cli.Error);
        Assert.Contains($"The newest backup you can restore is {Newest}", _cli.Error, StringComparison.Ordinal);

        // The order of AC-16: list, verify, postgres up, stop orvano, the one off restore, then the stack up.
        var lines = Lines;
        int At(string line) => lines.IndexOf(line) is var i and >= 0 ? i : throw new InvalidOperationException($"No docker run {line}");
        var list = At(RunNoDeps("backup list"));
        var verify = At(RunNoDeps($"backup verify {Newest}"));
        var postgres = At($"{Prefix(Dir)} up --detach --wait postgres");
        var stop = At($"{Prefix(Dir)} stop orvano");
        var restore = lines.FindIndex(line => line.EndsWith($" --name {RestoreName()} --entrypoint dotnet orvano Orvano.Host.dll backup restore {Newest}", StringComparison.Ordinal));
        var up = At($"{Prefix(Dir)} up --detach --remove-orphans");
        Assert.True(list < verify && verify < postgres && postgres < stop && stop < restore && restore < up, string.Join('\n', lines));
        Assert.Single(_cli.Api.To(HttpMethod.Get, "/readyz"));

        Assert.Contains("Taking a safety backup of what is there now", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("a_new_stage", _cli.Error, StringComparison.Ordinal);
        Assert.Contains($"Restored backup {Newest} (made by Orvano 0.3.0) into Orvano 0.3.1.", _cli.Out, StringComparison.Ordinal);
        Assert.Contains($"Safety backup: {Safety}", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("Orvano is running at https://orvano.example.com/console/", _cli.Out, StringComparison.Ordinal);
        AssertNoSecretLeaked();
    }

    /// <summary>
    /// The bucket (and the master key) put into .env after orvano started, as the recovery onto a new server asks: the
    /// running container does not know them, and one in a restart loop refuses <c>exec</c>.
    /// </summary>
    [Theory]
    [InlineData("the running container's own settings")]
    [InlineData("a restart loop")]
    public async Task Every_backup_command_reads_env_as_it_is_now_and_needs_nothing_of_the_running_container(string why)
    {
        File.AppendAllText(Path.Combine(Dir, ".env"), "ORVANO_BACKUP_TARGET=s3\nORVANO_BACKUP_S3_BUCKET=offsite\n");
        _cli.Docker.Containers = _cli.Docker.Running = true;
        ScriptList();
        ScriptVerify(Newest);
        ScriptRestore(Newest, null);
        _cli.Docker.On("backup create", 0, $$$"""{"result":{"backup_id":"{{{Newest}}}","status":"succeeded","total_bytes":2048}}""" + "\n");
        _cli.Docker.On(" exec -T orvano", _ => why == "a restart loop"
            ? new ProcessResult(1, "", "Error response from daemon: Container c0ffee is restarting, wait until the container is running\n")
            : new ProcessResult(0, """{"result":{"backups":[]}}""" + "\n", ""));

        Assert.True(await RunAsync("server", "restore", "--yes", "--json") == 0, _cli.Error);
        Assert.Contains(RunNoDeps("backup list"), Lines);
        Assert.Contains(RunNoDeps($"backup verify {Newest}"), Lines);

        Assert.True(await RunAsync("server", "backups", "--json") == 0, _cli.Error);
        Assert.Equal("s3://offsite/", (string?)_cli.OutJson["location"]);
        Assert.Equal(3, _cli.OutJson["backups"]!.AsArray().Count);

        Assert.True(await RunAsync("server", "backup", "--json") == 0, _cli.Error);
        Assert.Equal(Newest, (string?)_cli.OutJson["backup_id"]);
        Assert.DoesNotContain(Lines, line => line.Contains(" exec ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restore_from_a_folder_with_json_mounts_it_for_verify_and_restore()
    {
        Directory.CreateDirectory(Source);
        _cli.Docker.Containers = _cli.Docker.Running = true;
        ScriptVerify(Older);
        ScriptRestore(Older, null);

        var code = await RunAsync("server", "restore", "--backup", Older, "--from", Source, "--into-empty", "--yes", "--json");

        Assert.True(code == 0, _cli.Error);
        Assert.Contains(RunNoDeps($"backup verify {Older} --source /restore-source", Source), Lines);
        Assert.Contains($"{Prefix(Dir)} run --rm --no-deps -T --name {RestoreName()} --volume {Source}:/restore-source:ro --entrypoint dotnet orvano Orvano.Host.dll backup restore {Older} --source /restore-source --into-empty", Lines);
        Assert.DoesNotContain(Lines, line => line.Contains("backup list", StringComparison.Ordinal));
        var result = _cli.OutJson;
        Assert.Equal(Older, (string?)result["backup_id"]);
        Assert.Null(result["safety_backup_id"]);
        Assert.Equal("0.3.0", (string?)result["backup_version"]);
        Assert.Equal("0.3.1", (string?)result["orvano_version"]);
        Assert.Equal("https://orvano.example.com/console/", (string?)result["url"]);
        Assert.True(Directory.Exists(BackupPath));
    }

    // covers: spec 0105, AC-16
    [Theory]
    [InlineData("Api__ConsoleUrl: ${ORVANO_CONSOLE_DOMAIN:-}", "https://console.example.com/console/")]
    [InlineData("from before the setting", "https://orvano.example.com/console/")]
    public async Task Restore_names_the_console_address_only_when_the_files_serve_it(string compose, string url)
    {
        File.AppendAllText(Path.Combine(Dir, ".env"), "ORVANO_CONSOLE_DOMAIN=console.example.com\n");
        File.WriteAllText(Path.Combine(Dir, "compose.yaml"), compose);
        Directory.CreateDirectory(BackupPath);
        _cli.Docker.Containers = _cli.Docker.Running = true;
        ScriptList();
        ScriptVerify(Newest);
        ScriptRestore(Newest, Safety);

        var code = await RunAsync("server", "restore", "--yes", "--json");

        Assert.True(code == 0, _cli.Error);
        Assert.Equal(url, (string?)_cli.OutJson["url"]);
    }

    [Fact]
    public async Task Restore_with_no_terminal_and_no_yes_exits_8_and_stops_nothing()
    {
        _cli.Docker.Containers = _cli.Docker.Running = true;
        ScriptVerify(Older);
        ScriptRestore(Older, Safety);

        var code = await RunAsync("server", "restore", "--backup", Older, "--json");

        Assert.Equal(ExitCodes.ConfirmationRequired, code);
        Assert.Equal("cli.confirmation_required", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains($"sudo orvano server restore --backup {Older} --dir {Dir} --yes", (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain(Lines, line => line.EndsWith(" stop orvano", StringComparison.Ordinal) || line.Contains("backup restore", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("restore\n", true)]
    [InlineData("yes\n", false)]
    [InlineData("", false)]
    public async Task Restore_at_a_terminal_goes_on_only_after_the_typed_word_restore(string typed, bool goesOn)
    {
        _cli.Terminal = true;
        _cli.Input = typed;
        _cli.Docker.Containers = _cli.Docker.Running = true;
        ScriptVerify(Older);
        ScriptRestore(Older, Safety);

        var code = await RunAsync("server", "restore", "--backup", Older);

        Assert.Contains("Type restore to go on", _cli.Error, StringComparison.Ordinal);
        Assert.Equal(goesOn ? 0 : ExitCodes.ConfirmationRequired, code);
        Assert.Equal(goesOn, Lines.Any(line => line.Contains("backup restore", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_failed_restore_leaves_orvano_stopped_and_names_the_safety_backup()
    {
        _cli.Docker.Containers = _cli.Docker.Running = true;
        ScriptVerify(Older);
        _cli.Docker.On("backup restore bkp_", 1, $$$"""
            {"stage":"safety_backup"}
            {"stage":"restore_dump"}
            {"error":{"reason":"restore_failed","message":"pg_restore stopped: password {{{PostgresPassword}}} refused.","safety_backup_id":"{{{Safety}}}"}}

            """);

        var code = await RunAsync("server", "restore", "--backup", Older, "--yes");

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("(cli.backup_restore_failed)", _cli.Error, StringComparison.Ordinal);
        Assert.Contains($"Safety backup: {Safety}.", _cli.Error, StringComparison.Ordinal);
        Assert.Contains($"sudo orvano server restore --backup {Safety}", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Orvano stays stopped", _cli.Error, StringComparison.Ordinal);
        Assert.Contains($"{Prefix(Dir)} stop orvano", Lines);
        Assert.DoesNotContain(Lines, line => line.EndsWith(" up --detach --remove-orphans", StringComparison.Ordinal));
        Assert.Empty(_cli.Api.Requests);
        AssertNoSecretLeaked();
    }

    [Theory]
    [InlineData("not_empty", ExitCodes.Conflict)]
    [InlineData("privileges", ExitCodes.Forbidden)]
    [InlineData("store_mismatch", ExitCodes.Conflict)]
    [InlineData("out_of_space", ExitCodes.Failed)]
    [InlineData("in_progress", ExitCodes.Conflict)]
    [InlineData("Weird Reason!", ExitCodes.Failed)]
    public async Task A_restore_failure_exits_by_its_reason(string reason, int exitCode)
    {
        _cli.Docker.Containers = _cli.Docker.Running = true;
        ScriptVerify(Older);
        _cli.Docker.On("backup restore bkp_", 1, $$$"""{"error":{"reason":"{{{reason}}}","message":"It stopped.","safety_backup_id":null}}""" + "\n");

        var code = await RunAsync("server", "restore", "--backup", Older, "--yes", "--json");

        Assert.Equal(exitCode, code);
        var expected = reason.All(c => char.IsAsciiLetterLower(c) || c == '_') ? reason : "failed";
        Assert.Equal($"cli.backup_{expected}", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains(reason == "out_of_space" || reason == "in_progress" ? "Nothing was changed" : "--abandon",
            (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_backup_that_fails_verify_restores_nothing()
    {
        _cli.Docker.Containers = _cli.Docker.Running = true;
        _cli.Docker.On("backup verify", 1, """{"error":{"reason":"newer_version","message":"Orvano 0.4.0 made this backup; this is 0.3.1.","safety_backup_id":null}}""" + "\n");

        var code = await RunAsync("server", "restore", "--backup", Older, "--yes", "--json");

        Assert.Equal(ExitCodes.Invalid, code);
        Assert.Equal("cli.backup_newer_version", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("Install the Orvano version", (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain(Lines, line => line.EndsWith(" stop orvano", StringComparison.Ordinal));
    }

    [Fact]
    public async Task No_usable_backup_is_not_found()
    {
        Directory.CreateDirectory(BackupPath);
        _cli.Docker.On("backup list", 0, $$$"""{"result":{"backups":[{{{Entry(Unusable, "manual", "2026-12-15T09:00:00Z", false, "newer_version")}}}]}}""" + "\n");

        var code = await RunAsync("server", "restore", "--yes", "--json");

        Assert.Equal(ExitCodes.NotFound, code);
        Assert.Equal("cli.backup_not_found", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains(RunNoDeps("backup list"), Lines);
    }

    [Fact]
    public async Task A_restore_dry_run_verifies_and_changes_nothing()
    {
        _cli.Docker.Containers = _cli.Docker.Running = true;
        ScriptVerify(Older);

        var code = await RunAsync("server", "restore", "--backup", Older, "--dry-run", "--json");

        Assert.Equal(0, code);
        Assert.True((bool)_cli.OutJson["dry_run"]!);
        Assert.Contains(_cli.OutJson["commands"]!.AsArray(), c => (string?)c == $"docker {Prefix(Dir)} run --rm --no-deps -T --name orvano-restore-<id> --entrypoint dotnet orvano Orvano.Host.dll backup restore {Older}");
        Assert.DoesNotContain(Lines, line => line.EndsWith(" stop orvano", StringComparison.Ordinal) || line.Contains("backup restore", StringComparison.Ordinal));
        Assert.False(Directory.Exists(BackupPath));
    }

    /// <summary>The name of the one container that restores.</summary>
    private string RestoreName()
    {
        var run = Assert.Single(_cli.Docker.Runs, r => r.Arguments.Contains("restore") && r.Arguments.Contains("--name"));
        var name = run.Arguments[run.Arguments.ToList().IndexOf("--name") + 1];
        Assert.Matches("^orvano-restore-[0-9a-f]{32}$", name);
        return name;
    }

    /// <summary>Without its client the container would go on, and a second restore could start beside it.</summary>
    [Fact]
    public async Task A_restore_stopped_with_ctrl_c_removes_its_container()
    {
        _cli.Docker.Containers = _cli.Docker.Running = true;
        ScriptVerify(Older);
        _cli.Docker.On("backup restore bkp_", _ =>
        {
            _cli.Interrupt();
            throw new OperationCanceledException();
        });

        Assert.NotEqual(0, await RunAsync("server", "restore", "--backup", Older, "--yes"));

        Assert.Equal($"rm --force {RestoreName()}", Lines[^1]);
    }

    /// <summary>A printed command works as it stands: it names the folder, and the source the backup was found in.</summary>
    [Fact]
    public async Task Every_printed_command_names_the_folder_and_the_source()
    {
        Directory.CreateDirectory(Source);
        _cli.Docker.Containers = _cli.Docker.Running = true;
        ScriptList();

        Assert.Equal(0, await RunAsync("server", "backups", "--from", Source));
        Assert.Contains($"Restore one with: sudo orvano server restore --backup {Newest} --from {Source} --dir {Dir}\n", _cli.Out, StringComparison.Ordinal);

        ScriptVerify(Older);
        foreach (var (reason, safety, hint) in new[]
        {
            ("restore_failed", $"\"{Safety}\"", $"sudo orvano server restore --backup {Safety} --dir {Dir}"),
            ("restore_failed", "null", $"sudo orvano server restore --abandon --dir {Dir}"),
            ("in_progress", "null", $"sudo orvano server init --dir {Dir}"),
        })
        {
            _cli.Docker.On("backup restore bkp_", 1, $$$"""{"error":{"reason":"{{{reason}}}","message":"It stopped.","safety_backup_id":{{{safety}}}}}""" + "\n");
            Assert.NotEqual(0, await RunAsync("server", "restore", "--backup", Older, "--from", Source, "--yes", "--json"));
            Assert.Contains(hint, (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
        }

        _cli.Docker.On("backup verify", 1, """{"error":{"reason":"not_found","message":"No such backup."}}""" + "\n");
        Assert.NotEqual(0, await RunAsync("server", "restore", "--backup", Older, "--from", Source, "--yes", "--json"));
        Assert.Contains($"sudo orvano server backups --from {Source} --dir {Dir}", (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);

        _cli.Docker.On("backup list", 0, """{"result":{"backups":[]}}""" + "\n");
        Assert.NotEqual(0, await RunAsync("server", "restore", "--from", Source, "--yes", "--json"));
        Assert.Contains($"sudo orvano server backups --from {Source} --dir {Dir}", (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);

        _cli.Os = "macos";
        Assert.NotEqual(0, await RunAsync("server", "backup", "--json"));
        Assert.Contains($"sudo orvano server backup --dir {Dir}", (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Abandon_stops_orvano_and_removes_the_marker_only()
    {
        _cli.Docker.On("backup restore --abandon", 0, """{"result":{"abandoned":true}}""" + "\n");

        var code = await RunAsync("server", "restore", "--abandon");

        Assert.Equal(0, code);
        var lines = Lines;
        Assert.True(lines.IndexOf($"{Prefix(Dir)} stop orvano") < lines.IndexOf(RunNoDeps("backup restore --abandon")));
        Assert.Contains("The restore marker is removed", _cli.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(lines, line => line.Contains(" up ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("--backup")]
    [InlineData("--into-empty")]
    public async Task Abandon_takes_no_restore_flags(string flag)
    {
        string[] args = flag == "--backup" ? ["server", "restore", "--abandon", flag, Older] : ["server", "restore", "--abandon", flag];

        var code = await RunAsync(args);

        Assert.Equal(ExitCodes.Usage, code);
    }

    [Fact]
    public async Task A_backup_flag_that_is_not_an_id_is_a_usage_error()
    {
        var code = await RunAsync("server", "restore", "--backup", "../etc", "--yes");

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Empty(_cli.Docker.Runs);
    }

    // ---- The checks every command shares ---------------------------------------------------------------------------

    [Theory]
    [InlineData("backup")]
    [InlineData("backups")]
    [InlineData("restore")]
    public async Task Each_command_runs_only_on_linux(string command)
    {
        _cli.Os = "macos";

        var code = await RunAsync("server", command, "--json");

        Assert.Equal(ExitCodes.Unavailable, code);
        Assert.Equal("cli.server_unsupported", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Empty(_cli.Docker.Runs);
    }

    [Fact]
    public async Task A_folder_with_no_env_is_not_set_up()
    {
        var code = await _cli.RunAsync("server", "backup", "--dir", Path.Combine(_cli.Work, "elsewhere"), "--json");

        Assert.Equal(ExitCodes.NotFound, code);
        Assert.Equal("cli.server_not_set_up", (string?)_cli.ErrorJson["error"]!["code"]);
    }

    [Fact]
    public async Task An_existing_backup_folder_gets_its_mode_and_owner_back()
    {
        _cli.Docker.Containers = _cli.Docker.Running = true;
        _cli.Docker.On("backup create", 0, $$$"""
            {"result":{"backup_id":"{{{Newest}}}","status":"succeeded","total_bytes":1}}

            """);
        Directory.CreateDirectory(BackupPath);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(BackupPath, (UnixFileMode)Convert.ToInt32("755", 8));
        }

        Assert.Equal(0, await RunAsync("server", "backup", "--json"));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(ServerFolder.FolderMode, File.GetUnixFileMode(BackupPath));
        }

        Assert.Equal(["1654:1654", BackupPath], Assert.Single(_cli.Docker.Runs, r => r.File == "chown").Arguments);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("link")]
    public async Task A_backup_path_that_is_not_a_real_folder_is_refused_before_anything_runs(string kind)
    {
        _cli.Docker.Containers = _cli.Docker.Running = true;
        if (kind == "file")
        {
            await File.WriteAllTextAsync(BackupPath, "not a folder", TestContext.Current.CancellationToken);
        }
        else
        {
            var target = Path.Combine(_cli.Work, "elsewhere");
            Directory.CreateDirectory(target);
            Directory.CreateSymbolicLink(BackupPath, target);
        }

        var code = await RunAsync("server", "backup", "--json");

        Assert.Equal(ExitCodes.Invalid, code);
        Assert.Equal("cli.input_invalid", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains(kind == "file" ? "is a file" : "is a link", (string?)_cli.ErrorJson["error"]!["detail"], StringComparison.Ordinal);
        Assert.DoesNotContain(_cli.Docker.Runs, r => r.File == "chown");
        Assert.DoesNotContain(Lines, line => line.Contains("backup create", StringComparison.Ordinal));
    }

    /// <summary>The backup folder is handed to the orvano user, so it is one that holds nothing else of the server.</summary>
    [Theory]
    [InlineData("backup", ".")]
    [InlineData("backup", "..")]
    [InlineData("backup", "{dir}/")]
    [InlineData("backup", "{dir}/../orvano")]
    [InlineData("backup", "../..")]
    [InlineData("backup", "previous")]
    [InlineData("backup", "previous/0.3.0")]
    [InlineData("backup", ".upgrade")]
    [InlineData("backups", ".")]
    [InlineData("restore", ".")]
    [InlineData("upgrade", ".")]
    [InlineData("rollback", ".")]
    public async Task A_backup_path_that_holds_the_servers_own_files_is_refused_before_anything_runs(string command, string path)
    {
        File.AppendAllText(Path.Combine(Dir, ".env"), $"ORVANO_BACKUP_PATH={path.Replace("{dir}", Dir, StringComparison.Ordinal)}\n");
        _cli.Docker.Containers = _cli.Docker.Running = true;
        ScriptList();
        ScriptVerify(Newest);
        ScriptRestore(Newest, null);

        var code = await RunAsync(command is "backup" or "backups" ? ["server", command, "--json"] : ["server", command, "--yes", "--json"]);

        Assert.Equal(ExitCodes.Invalid, code);
        Assert.Equal("cli.input_invalid", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("ORVANO_BACKUP_PATH", (string?)_cli.ErrorJson["error"]!["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain(_cli.Docker.Runs, r => r.File == "chown");
        Assert.DoesNotContain(Lines, line => line.StartsWith("compose --project-name", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("backups")]
    [InlineData("backups/daily")]
    [InlineData("previous-backups")]
    [InlineData("{dir}-backups")]
    public async Task A_backup_path_of_its_own_is_taken_inside_or_beside_the_server_folder(string path)
    {
        File.AppendAllText(Path.Combine(Dir, ".env"), $"ORVANO_BACKUP_PATH={path.Replace("{dir}", Dir, StringComparison.Ordinal)}\n");
        _cli.Docker.Containers = _cli.Docker.Running = true;
        _cli.Docker.On("backup create", 0, $$$"""{"result":{"backup_id":"{{{Newest}}}","status":"succeeded","total_bytes":1}}""" + "\n");

        Assert.True(await RunAsync("server", "backup", "--json") == 0, _cli.Error);

        Assert.Single(_cli.Docker.Runs, r => r.File == "chown");
    }

    [Theory]
    [InlineData("old-backups", ExitCodes.Usage, "cli.usage")]
    [InlineData("/srv/old:backups", ExitCodes.Invalid, "cli.input_invalid")]
    [InlineData("/srv/old,backups", ExitCodes.Invalid, "cli.input_invalid")]
    [InlineData("/no/such/folder/for/the/test", ExitCodes.Invalid, "cli.input_invalid")]
    public async Task A_from_folder_that_a_mount_cannot_take_is_refused_before_anything_runs(string from, int exitCode, string error)
    {
        _cli.Docker.Containers = _cli.Docker.Running = true;

        var code = await RunAsync("server", "restore", "--backup", Older, "--from", from, "--yes", "--json");

        Assert.Equal(exitCode, code);
        Assert.Equal(error, (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.DoesNotContain(Lines, line => line.Contains("backup ", StringComparison.Ordinal) || line.EndsWith(" stop orvano", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_chown_stops_the_backup()
    {
        _cli.Docker.Containers = _cli.Docker.Running = true;
        _cli.Docker.On($"1654:1654 {BackupPath}", 1, "", "chown: changing ownership: Operation not permitted\n");

        var code = await RunAsync("server", "backup", "--json");

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Equal("cli.server_backup_folder", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.DoesNotContain(Lines, line => line.Contains("backup create", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ORVANO_MASTER_KEY", true)]
    [InlineData("ORVANO_PREVIOUS_MASTER_KEYS", true)]
    [InlineData("ORVANO_BACKUP_S3_ACCESS_KEY_ID", true)]
    [InlineData("ORVANO_BACKUP_S3_SECRET_ACCESS_KEY", true)]
    [InlineData("POSTGRES_PASSWORD", true)]
    [InlineData("ORVANO_SETUP_TOKEN", true)]
    [InlineData("ORVANO_DNS_API_TOKEN", true)]
    [InlineData("ORVANO_DOMAIN", false)]
    [InlineData("ORVANO_BACKUP_PATH", false)]
    public void The_secret_names(string name, bool secret) => Assert.Equal(secret, ServerBackups.IsSecretName(name));

    [Fact]
    public void Each_image_text_is_one_printable_line()
    {
        Assert.Equal("a b [31mred", BackupLines.Printable("a\nb\u001b[31mred"));
        Assert.Equal("Loading the database dump", BackupLines.StageText("restore_dump"));
        Assert.Equal("something_new", BackupLines.StageText("something_new"));
    }

    [Fact]
    public void The_commands_are_pinned()
    {
        // cli/commands.yaml lists operations only, and these commands have none, so they are pinned here.
        var root = Cli.Build(_cli.Host(TextWriter.Null, TextWriter.Null));
        var server = Assert.Single(root.Subcommands, c => c.Name == "server");
        Assert.Equal(["--dir"], Assert.Single(server.Subcommands, c => c.Name == "backup").Options.Select(o => o.Name));
        Assert.Equal(["--dir", "--from"], Assert.Single(server.Subcommands, c => c.Name == "backups").Options.Select(o => o.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["--abandon", "--backup", "--dir", "--from", "--into-empty", "--yes"],
            Assert.Single(server.Subcommands, c => c.Name == "restore").Options.Select(o => o.Name).Order(StringComparer.Ordinal));
    }
}
