using Orvano.Cli.Commands.Server;
using Orvano.Cli.Core;
using Orvano.Wire.Ids;

namespace Orvano.Cli.Tests.Server;

/// <summary>
/// An upgrade or a rollback that did not end (spec 0095, AC-13, AC-14 and AC-16), at each stage it can stop at: what a
/// rerun, a rollback, a restore, an init and a status then do. A backup is never restored over an Orvano that ran after
/// it without a question and a safety backup.
/// </summary>
public sealed partial class ServerUpgradeCommandTests
{
    /// <summary>A time after every backup ID of these tests: orvano ran again after the backup, then stopped.</summary>
    private const string AfterTheBackup = "2099-01-01T00:00:00.123456789Z";

    private ServerFolder Folder => new(_cli.Host(TextWriter.Null, TextWriter.Null), Dir);

    private bool Restored => Lines.Any(line => line.Contains("backup restore bkp_", StringComparison.Ordinal));

    private string ErrorText => $"{_cli.ErrorJson["error"]!["detail"]} {_cli.ErrorJson["error"]!["hint"]}";

    private void Write(string stage, string status = UpgradeStatuses.Running, string? backup = null, string? failure = null) =>
        UpgradeFiles.WriteRecord(Folder, new UpgradeRecord(1, "0.3.0", "0.4.0", backup ?? Backup, "2026-12-22T12:00:00Z", stage, status, failure, "2026-12-08T11:00:00Z", null, null));

    /// <summary>The folder after the swap: the new files and pin, the old ones in <c>previous/0.3.0/</c>.</summary>
    private void Swap(bool caddy = true, bool env = true, bool release = true)
    {
        UpgradeFiles.SavePrevious(Folder, "0.3.0");
        File.WriteAllBytes(Path.Combine(Dir, "compose.yaml"), ServerAssets.Compose);
        if (caddy)
        {
            File.WriteAllBytes(Path.Combine(Dir, "Caddyfile"), ServerAssets.Caddyfile);
        }

        if (env)
        {
            File.WriteAllText(Path.Combine(Dir, ".env"), Env.Replace("ORVANO_VERSION=0.3.0", "ORVANO_VERSION=0.4.0", StringComparison.Ordinal));
        }

        if (release)
        {
            UpgradeFiles.WriteRelease(Folder, "0.4.0");
        }
    }

    private void ScriptFailedMigration() =>
        _cli.Docker.On("instance migrate", 1, """{"error":{"reason":"migration_failed","message":"It failed."}}""" + "\n");

    /// <summary>The next starts never become healthy until <see cref="Recover"/>.</summary>
    private void BreakStart() => _cli.Docker.Health = "starting";

    private void Recover() => _cli.Docker.Health = "healthy";

    /// <summary>An upgrade whose migration fails, whose backup is restored, and whose start then takes too long.</summary>
    private async Task RollBackWithoutAStartAsync()
    {
        ScriptStatus();
        ScriptBackup();
        ScriptRestore();
        _cli.Docker.On("instance migrate", _ =>
        {
            BreakStart();
            return new ProcessResult(1, """{"error":{"reason":"migration_failed","message":"It failed."}}""" + "\n", "");
        });
        Assert.Equal(ExitCodes.Failed, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.Equal("cli.rollback_failed", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Equal("running", (string?)Record["status"]);
        Assert.Equal("restored", (string?)Record["stage"]);
        Assert.True(Restored);
        _cli.Docker.Runs.Clear();
    }

    // ---- The way back cut short: upgrade run again ----------------------------------------------------------------

    [Fact]
    public async Task A_rerun_after_the_restore_starts_orvano_and_restores_nothing_again()
    {
        await RollBackWithoutAStartAsync();
        Assert.Contains("restores nothing again", ErrorText, StringComparison.Ordinal);
        Assert.DoesNotContain("restore --backup", ErrorText, StringComparison.Ordinal);
        Recover();

        Assert.Equal(ExitCodes.Failed, await RunAsync("server", "upgrade", "--json"));

        Assert.False(Restored, string.Join('\n', Lines));
        Assert.DoesNotContain(Lines, line => line.Contains(" stop orvano", StringComparison.Ordinal));
        Assert.Equal("cli.upgrade_failed", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("Orvano 0.3.0 runs again", ErrorText, StringComparison.Ordinal);
        Assert.DoesNotContain("nothing is lost", ErrorText, StringComparison.Ordinal);
        Assert.Equal("rolled_back", (string?)Record["status"]);
        Assert.Equal("migration_failed", (string?)Record["failure_reason"]);

        // The record is settled, so the same upgrade can be tried afresh.
        ScriptMigrate();
        Assert.Equal(0, await RunAsync("server", "upgrade", "--yes", "--json"));
    }

    [Fact]
    public async Task A_rerun_after_a_start_cut_off_restores_nothing_again()
    {
        ScriptStatus();
        ScriptBackup();
        ScriptRestore();
        ScriptFailedMigration();
        var cut = true;
        _cli.Docker.On(" up --detach --remove-orphans", _ =>
        {
            _cli.Docker.Running = true;
            if (cut)
            {
                cut = false;
                _cli.Interrupt();
                throw new OperationCanceledException();
            }

            return new ProcessResult(0, "", "");
        });
        Assert.NotEqual(0, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.Equal("restored", (string?)Record["stage"]);
        _cli.Docker.Runs.Clear();

        Assert.Equal(ExitCodes.Failed, await RunAsync("server", "upgrade", "--yes", "--json"));

        Assert.False(Restored);
        Assert.Equal("rolled_back", (string?)Record["status"]);
    }

    [Fact]
    public async Task A_restore_that_works_settles_a_rollback_that_did_not_end()
    {
        await RollBackWithoutAStartAsync();
        Recover();
        ScriptVerify();

        Assert.True(await RunAsync("server", "restore", "--backup", Backup, "--yes", "--json") == 0, _cli.Error);

        Assert.Equal("rolled_back", (string?)Record["status"]);
        _cli.Docker.Runs.Clear();
        ScriptMigrate();
        Assert.Equal(0, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.False(Restored);
    }

    [Fact]
    public async Task A_rerun_before_the_restore_leaves_an_old_version_that_runs_healthy_alone()
    {
        Write(UpgradeStages.RollingBack);
        ScriptRestore();

        Assert.Equal(ExitCodes.Failed, await RunAsync("server", "upgrade", "--yes", "--json"));

        Assert.False(Restored);
        Assert.DoesNotContain(Lines, line => line.Contains(" stop orvano", StringComparison.Ordinal));
        Assert.Equal("rolled_back", (string?)Record["status"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_rerun_before_the_restore_asks_and_takes_a_safety_backup_when_orvano_ran_since(bool running)
    {
        UpgradeFiles.SavePrevious(Folder, "0.3.0");
        Write(UpgradeStages.RollingBack);
        ScriptRestore(Safety);
        _cli.Docker.Running = running;
        _cli.Docker.OrvanoStoppedAt = running ? "0001-01-01T00:00:00Z" : AfterTheBackup;
        _cli.Docker.Health = "unhealthy";

        Assert.Equal(ExitCodes.ConfirmationRequired, await RunAsync("server", "upgrade", "--json"));
        Assert.False(Restored);
        Assert.DoesNotContain(Lines, line => line.Contains(" stop orvano", StringComparison.Ordinal));
        Assert.Equal("running", (string?)Record["status"]);

        _cli.Terminal = true;
        _cli.Input = "upgrade\n";
        Assert.Equal(ExitCodes.ConfirmationRequired, await RunAsync("server", "upgrade"));
        Assert.False(Restored);

        _cli.Input = "rollback\n";
        _cli.Docker.On("backup restore bkp_", _ =>
        {
            Recover();
            return new ProcessResult(0, $$$"""{"result":{"backup_id":"{{{Backup}}}","safety_backup_id":"{{{Safety}}}","backup_version":"0.3.0","orvano_version":"0.3.0"}}""" + "\n", "");
        });
        Assert.Equal(ExitCodes.Failed, await RunAsync("server", "upgrade"));
        var restore = Assert.Single(Lines, line => line.Contains("backup restore bkp_", StringComparison.Ordinal));
        Assert.DoesNotContain("--skip-safety-backup", restore, StringComparison.Ordinal);
        Assert.Contains(Safety, _cli.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("nothing is lost", _cli.Error, StringComparison.Ordinal);
        Assert.Equal("rolled_back", (string?)Record["status"]);
    }

    [Fact]
    public async Task A_rerun_before_the_restore_goes_on_without_a_question_when_orvano_stayed_stopped()
    {
        Swap();
        Write(UpgradeStages.RollingBack);
        ScriptRestore();
        _cli.Docker.Running = false;

        Assert.Equal(ExitCodes.Failed, await RunAsync("server", "upgrade", "--json"));

        Assert.Contains(Lines, line => line.EndsWith($"backup restore {Backup} --skip-safety-backup", StringComparison.Ordinal));
        Assert.Contains("nothing is lost", ErrorText, StringComparison.Ordinal);
        Assert.Equal(OldCompose, File.ReadAllText(Path.Combine(Dir, "compose.yaml")));
        Assert.Contains("ORVANO_VERSION=0.3.0\n", Env, StringComparison.Ordinal);
        Assert.Equal("rolled_back", (string?)Record["status"]);
    }

    [Fact]
    public async Task A_rerun_before_the_restore_keeps_a_new_version_that_was_started_by_hand_and_runs_healthy()
    {
        Swap();
        Write(UpgradeStages.RollingBack);
        _cli.Docker.ServerImageTag = "0.4.0";

        Assert.Equal(0, await RunAsync("server", "upgrade", "--yes", "--json"));

        Assert.False(Restored);
        Assert.True((bool)_cli.OutJson["already_running"]!);
        Assert.Equal("succeeded", (string?)Record["status"]);
    }

    [Theory]
    [InlineData(UpgradeStages.Restored, "restored, and only the start is left")]
    [InlineData(UpgradeStages.RollingBack, "safety backup")]
    public async Task A_dry_run_of_a_rollback_that_did_not_end_says_what_it_would_do_and_writes_nothing(string stage, string says)
    {
        Write(stage);
        var before = File.ReadAllText(Path.Combine(Dir, "upgrade.json"));

        Assert.Equal(0, await RunAsync("server", "upgrade", "--dry-run", "--json"));

        Assert.Contains(_cli.OutJson["steps"]!.AsArray(), step => ((string?)step)!.Contains(says, StringComparison.Ordinal));
        Assert.Equal(before, File.ReadAllText(Path.Combine(Dir, "upgrade.json")));
        Assert.DoesNotContain(Lines, line => line.Contains(" stop ", StringComparison.Ordinal) || line.Contains(" up ", StringComparison.Ordinal));
    }

    // ---- An upgrade that did not end, met by a CLI of another version --------------------------------------------

    [Theory]
    [InlineData(UpgradeStages.Stopped)]
    [InlineData(UpgradeStages.RollingBack)]
    [InlineData(UpgradeStages.Restored)]
    public async Task A_later_cli_upgrades_an_old_version_that_runs_healthy_again(string stage)
    {
        _cli.CliVersion = "0.4.1";
        Write(stage);
        ScriptStatus();
        ScriptBackup();
        ScriptMigrate();

        Assert.True(await RunAsync("server", "upgrade", "--yes", "--json") == 0, _cli.Error);

        Assert.False(Restored);
        Assert.Equal("0.3.0", (string?)Record["from_version"]);
        Assert.Equal("0.4.1", (string?)Record["to_version"]);
        Assert.Equal("succeeded", (string?)Record["status"]);
    }

    [Theory]
    [InlineData(UpgradeStages.Swapped, UpgradeStatuses.Running)]
    [InlineData(UpgradeStages.Migrated, UpgradeStatuses.Running)]
    [InlineData(UpgradeStages.Swapped, UpgradeStatuses.Failed)]
    [InlineData(UpgradeStages.Migrated, UpgradeStatuses.StartFailed)]
    public async Task A_later_cli_upgrades_a_new_version_that_runs_healthy_after_all(string stage, string status)
    {
        Swap();
        _cli.Docker.ServerImageTag = "0.4.0";
        _cli.CliVersion = "0.4.1";
        Write(stage, status);
        ScriptStatus();
        ScriptBackup();
        ScriptMigrate();

        Assert.True(await RunAsync("server", "upgrade", "--yes", "--json") == 0, _cli.Error);

        Assert.Equal("0.4.0", (string?)Record["from_version"]);
        Assert.Equal("0.4.1", (string?)Record["to_version"]);
    }

    [Theory]
    [InlineData(UpgradeStages.BackedUp, UpgradeStatuses.Running)]
    [InlineData(UpgradeStages.Swapped, UpgradeStatuses.Running)]
    [InlineData(UpgradeStages.Restored, UpgradeStatuses.Running)]
    [InlineData(UpgradeStages.Migrated, UpgradeStatuses.StartFailed)]
    [InlineData(UpgradeStages.RollingBack, UpgradeStatuses.Succeeded)]
    public async Task A_later_cli_stops_at_an_upgrade_that_did_not_end_while_orvano_is_down(string stage, string status)
    {
        if (stage is not (UpgradeStages.BackedUp or UpgradeStages.Restored))
        {
            Swap();
        }

        _cli.CliVersion = "0.4.1";
        _cli.Docker.Running = false;
        Write(stage, status);

        Assert.Equal(ExitCodes.Conflict, await RunAsync("server", "upgrade", "--yes", "--json"));

        Assert.Contains("upgrade_unfinished", ErrorText, StringComparison.Ordinal);
        if (status == UpgradeStatuses.Running)
        {
            // Rollback refuses a running record, so the way out is that version's upgrade.
            Assert.Contains("CLI of version 0.4.0", ErrorText, StringComparison.Ordinal);
            Assert.DoesNotContain("server rollback", ErrorText, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("server rollback", ErrorText, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(Lines, line => line.Contains(" stop ", StringComparison.Ordinal) || line.Contains(" pull ", StringComparison.Ordinal));
    }

    // ---- The way forward cut short --------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_migration_that_fails_in_a_rerun_restores_nothing_when_orvano_ran_since_the_backup(bool running)
    {
        Swap();
        Write(UpgradeStages.Swapped);
        ScriptStatus();
        ScriptRestore();
        ScriptFailedMigration();
        _cli.Docker.Running = running;
        _cli.Docker.OrvanoStoppedAt = running ? "0001-01-01T00:00:00Z" : AfterTheBackup;

        Assert.Equal(ExitCodes.Failed, await RunAsync("server", "upgrade", "--yes", "--json"));

        Assert.False(Restored, string.Join('\n', Lines));
        Assert.Equal("failed", (string?)Record["status"]);
        Assert.Equal(Backup, (string?)Record["backup_id"]);
        Assert.Contains("ran after backup", ErrorText, StringComparison.Ordinal);
        Assert.Contains("server rollback", ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rerun_takes_a_new_backup_when_orvano_ran_since_the_old_one_and_is_stopped_again()
    {
        var old = BackupId.New().ToString();
        Write(UpgradeStages.BackedUp, backup: old);
        _cli.Docker.Running = false;
        _cli.Docker.OrvanoStoppedAt = AfterTheBackup;
        ScriptStatus();
        ScriptBackup();
        ScriptMigrate();

        Assert.Equal(0, await RunAsync("server", "upgrade", "--yes", "--json"));

        Assert.Contains(Lines, line => line.Contains("backup create --kind pre_upgrade", StringComparison.Ordinal));
        Assert.Equal(Backup, (string?)Record["backup_id"]);
    }

    [Fact]
    public async Task A_backup_that_fails_in_a_rerun_leaves_the_way_open_for_the_next_one()
    {
        ScriptStatus();
        ScriptMigrate();
        _cli.Docker.On("backup create", _ =>
        {
            _cli.Interrupt();
            throw new OperationCanceledException();
        });
        Assert.NotEqual(0, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.Equal("stopped", (string?)Record["stage"]);

        _cli.Docker.On("backup create", 1, """{"error":{"reason":"target_unwritable","message":"The backup folder cannot be written."}}""" + "\n");
        Assert.Equal(ExitCodes.Failed, await RunAsync("server", "upgrade", "--yes", "--json"));
        Assert.Contains("Orvano 0.3.0 runs again", ErrorText, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(Dir, "upgrade.json")));

        ScriptBackup();
        Assert.True(await RunAsync("server", "upgrade", "--yes", "--json") == 0, _cli.Error);
    }

    [Fact]
    public async Task A_record_that_says_failed_before_the_swap_blocks_nothing()
    {
        UpgradeFiles.WriteRecord(Folder, new UpgradeRecord(1, "0.3.0", "0.4.0", null, null, UpgradeStages.Stopped, UpgradeStatuses.Failed, "backup_failed", "2026-12-08T11:00:00Z", null, null));
        ScriptStatus();
        ScriptBackup();
        ScriptMigrate();

        Assert.True(await RunAsync("server", "upgrade", "--yes", "--json") == 0, _cli.Error);
    }

    [Fact]
    public async Task A_backup_folder_that_cannot_be_given_to_orvano_stops_the_upgrade_before_orvano_stops()
    {
        ScriptStatus();
        _cli.Docker.On("1654:1654", 1, error: "chown: Operation not permitted\n");

        Assert.Equal(ExitCodes.Failed, await RunAsync("server", "upgrade", "--yes", "--json"));

        Assert.Equal("cli.server_backup_folder", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.DoesNotContain(Lines, line => line.Contains(" stop orvano", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(Dir, "upgrade.json")));
    }

    /// <summary>A power cut at each moment of the swap, before its stage is recorded.</summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task A_swap_cut_off_half_way_is_finished_and_keeps_the_old_files(bool caddy, bool env, bool release)
    {
        ScriptStatus();
        ScriptMigrate();
        Swap(caddy, env, release);
        Write(UpgradeStages.BackedUp);
        _cli.Docker.Running = false;

        Assert.True(await RunAsync("server", "upgrade", "--yes", "--json") == 0, _cli.Error);

        Assert.DoesNotContain(Lines, line => line.Contains("backup create", StringComparison.Ordinal));
        Assert.Equal(OldCompose, File.ReadAllText(Path.Combine(Dir, "previous", "0.3.0", "compose.yaml")));
        Assert.Equal(OldCaddy, File.ReadAllText(Path.Combine(Dir, "previous", "0.3.0", "Caddyfile")));
        Assert.Equal(ServerAssets.Compose, File.ReadAllBytes(Path.Combine(Dir, "compose.yaml")));
        Assert.Equal(ServerAssets.Caddyfile, File.ReadAllBytes(Path.Combine(Dir, "Caddyfile")));
        Assert.Contains("ORVANO_VERSION=0.4.0\n", Env, StringComparison.Ordinal);
        Assert.Empty(UpgradeFiles.LocalChanges(Folder));
        Assert.Equal("succeeded", (string?)Record["status"]);
    }

    [Fact]
    public async Task A_change_of_ones_own_still_stops_a_rerun_after_a_swap_cut_off_half_way()
    {
        ScriptStatus();
        Swap(caddy: false, env: false, release: false);
        File.AppendAllText(Path.Combine(Dir, "Caddyfile"), "# my change\n");
        Write(UpgradeStages.BackedUp);
        _cli.Docker.Running = false;

        Assert.Equal(ExitCodes.Conflict, await RunAsync("server", "upgrade", "--yes", "--json"));

        Assert.Contains("local_changes", ErrorText, StringComparison.Ordinal);
        Assert.Contains("Caddyfile", ErrorText, StringComparison.Ordinal);
        Assert.DoesNotContain("compose.yaml in", ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dry_run_leaves_the_record_as_it_is()
    {
        Swap();
        _cli.Docker.ServerImageTag = "0.4.0";
        _cli.CliVersion = "0.5.0";
        Write(UpgradeStages.Migrated, UpgradeStatuses.StartFailed);
        var before = File.ReadAllText(Path.Combine(Dir, "upgrade.json"));

        Assert.True(await RunAsync("server", "upgrade", "--dry-run", "--json") == 0, _cli.Error);

        Assert.Equal(before, File.ReadAllText(Path.Combine(Dir, "upgrade.json")));
    }

    // ---- orvano server rollback cut short ------------------------------------------------------------------------

    [Fact]
    public async Task A_rollback_run_again_after_its_restore_starts_orvano_and_restores_nothing_again()
    {
        await UpgradeAsync();
        _cli.Docker.ServerImageTag = "0.4.0";
        ScriptVerify();
        _cli.Docker.On("backup restore bkp_", _ =>
        {
            BreakStart();
            _cli.Docker.ServerImageTag = "0.3.0";
            return new ProcessResult(0, $$$"""{"result":{"backup_id":"{{{Backup}}}","safety_backup_id":"{{{Safety}}}","backup_version":"0.3.0","orvano_version":"0.3.0"}}""" + "\n", "");
        });
        Assert.NotEqual(0, await RunAsync("server", "rollback", "--yes", "--json"));
        Assert.Equal("cli.rollback_failed", (string?)_cli.ErrorJson["error"]!["code"]);
        Assert.Contains("restores nothing again", ErrorText, StringComparison.Ordinal);
        Assert.Contains(Safety, ErrorText, StringComparison.Ordinal);
        Assert.Equal("restored", (string?)Record["stage"]);

        // Until it ended, init and status say how to end it.
        _cli.CliVersion = "0.3.0";
        Assert.Equal(ExitCodes.Conflict, await RunAsync("server", "init", "--json"));
        Assert.Contains("server rollback", ErrorText, StringComparison.Ordinal);
        ScriptStatus("up_to_date");
        Assert.Equal(ExitCodes.Unavailable, await RunAsync("server", "status"));
        Assert.Contains("the rollback to 0.3.0 did not finish", _cli.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("Undo it with", _cli.Out, StringComparison.Ordinal);

        // The backup may be gone by then: nothing needs it any more.
        _cli.Docker.Runs.Clear();
        _cli.Time.Advance(TimeSpan.FromDays(30));
        Recover();
        Assert.True(await RunAsync("server", "rollback", "--json") == 0, _cli.Error);
        Assert.False(Restored);
        Assert.DoesNotContain(Lines, line => line.Contains(" stop orvano", StringComparison.Ordinal));
        Assert.Equal("0.3.0", (string?)_cli.OutJson["to_version"]);
        Assert.Equal("rolled_back", (string?)Record["status"]);
    }

    [Fact]
    public async Task A_rollback_run_again_leaves_an_old_version_that_runs_healthy_alone()
    {
        Write(UpgradeStages.RollingBack, UpgradeStatuses.Succeeded);
        ScriptVerify();
        ScriptRestore(Safety);

        Assert.True(await RunAsync("server", "rollback", "--yes", "--json") == 0, _cli.Error);

        Assert.False(Restored);
        Assert.Equal("rolled_back", (string?)Record["status"]);
    }

    [Fact]
    public async Task A_rollback_run_again_before_its_restore_asks_and_keeps_the_safety_backup()
    {
        Write(UpgradeStages.RollingBack, UpgradeStatuses.Succeeded);
        _cli.Docker.Running = false;
        ScriptVerify();
        ScriptRestore(Safety);

        Assert.Equal(ExitCodes.ConfirmationRequired, await RunAsync("server", "rollback", "--json"));
        Assert.False(Restored);

        Assert.True(await RunAsync("server", "rollback", "--yes", "--json") == 0, _cli.Error);
        Assert.Contains(Lines, line => line.EndsWith($"backup restore {Backup}", StringComparison.Ordinal));
        Assert.Equal(Safety, (string?)_cli.OutJson["safety_backup_id"]);
    }

    [Fact]
    public async Task A_dry_run_of_a_rollback_whose_restore_is_done_plans_the_start_only()
    {
        Write(UpgradeStages.Restored, UpgradeStatuses.Succeeded);

        Assert.Equal(0, await RunAsync("server", "rollback", "--dry-run", "--json"));

        Assert.EndsWith("up --detach --remove-orphans", (string?)Assert.Single(_cli.OutJson["commands"]!.AsArray()), StringComparison.Ordinal);
        Assert.Equal("succeeded", (string?)Record["status"]);
    }

    // ---- The hints (AC-14, AC-17) ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(UpgradeStages.BackedUp)]
    [InlineData(UpgradeStages.Swapped)]
    [InlineData(UpgradeStages.Restored)]
    public async Task Init_names_only_the_command_that_ends_an_upgrade(string stage)
    {
        Write(stage);

        Assert.Equal(ExitCodes.Conflict, await RunAsync("server", "init", "--json"));

        Assert.Contains($"sudo orvano server upgrade --dir {Dir}", ErrorText, StringComparison.Ordinal);
        Assert.Contains("CLI of version 0.4.0", ErrorText, StringComparison.Ordinal);
        Assert.DoesNotContain("server rollback", ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_of_a_rollback_that_did_not_end_names_the_upgrade_that_ends_it()
    {
        Write(UpgradeStages.Restored);
        ScriptStatus("up_to_date");

        Assert.Equal(ExitCodes.Unavailable, await RunAsync("server", "status"));

        Assert.Contains("the rollback to 0.3.0 did not finish", _cli.Out, StringComparison.Ordinal);
        Assert.Contains($"sudo orvano server upgrade --dir {Dir}", _cli.Out, StringComparison.Ordinal);
    }

    /// <summary>A way back stopped with Ctrl-C: the restore's container goes too, so the rerun's is the only one.</summary>
    [Theory]
    [InlineData("upgrade")]
    [InlineData("rollback")]
    public async Task A_way_back_stopped_with_ctrl_c_removes_its_container(string command)
    {
        Write(UpgradeStages.RollingBack, command == "upgrade" ? UpgradeStatuses.Running : UpgradeStatuses.Succeeded);
        UpgradeFiles.SavePrevious(Folder, "0.3.0");
        _cli.Docker.Running = false;
        ScriptVerify();
        _cli.Docker.On("backup restore bkp_", _ =>
        {
            _cli.Interrupt();
            throw new OperationCanceledException();
        });

        Assert.NotEqual(0, await RunAsync("server", command, "--yes"));

        Assert.Matches("^rm --force orvano-restore-[0-9a-f]{32}$", Lines[^1]);
    }

    [Theory]
    [InlineData("backup_missing")]
    [InlineData("backup_expired")]
    [InlineData("files_missing")]
    [InlineData("no_upgrade")]
    public async Task A_rollback_that_cannot_run_names_a_restore_for_this_folder(string reason)
    {
        if (reason != "no_upgrade")
        {
            Swap();
            UpgradeFiles.WriteRecord(Folder, new UpgradeRecord(1, "0.3.0", "0.4.0", reason == "backup_missing" ? null : Backup,
                reason == "backup_expired" ? "2000-01-01T00:00:00Z" : null, UpgradeStages.Started, UpgradeStatuses.Succeeded, null, "2026-12-08T11:00:00Z", null, null));
        }

        if (reason == "files_missing")
        {
            Directory.Delete(Path.Combine(Dir, "previous"), recursive: true);
        }

        Assert.Equal(ExitCodes.Conflict, await RunAsync("server", "rollback", "--yes", "--json"));

        Assert.Contains(reason, ErrorText, StringComparison.Ordinal);
        Assert.Contains($"sudo orvano server restore --dir {Dir}", ErrorText, StringComparison.Ordinal);
    }
}
