using System.CommandLine;
using System.Globalization;
using System.Text;
using Orvano.Cli.Core;
using Orvano.Wire.Versions;

namespace Orvano.Cli.Commands.Server;

/// <summary>
/// <c>orvano server rollback</c> (spec 0095, AC-16): goes back to the version before the last upgrade by restoring its
/// <c>pre_upgrade</c> backup with the old image, exactly as <c>server restore</c> does (with its safety backup), after
/// putting the old files and pin back. Everything written since that backup is lost, which it says before it asks.
/// </summary>
internal static class ServerRollback
{
    public static Task RunAsync(CliContext outer, ParseResult parse, string dir, bool yes, CancellationToken cancellationToken) =>
        ServerBackups.WithRedactorAsync(outer, parse, (context, redactor) => RollBackAsync(context, redactor, dir, yes, cancellationToken));

    private static async Task RollBackAsync(CliContext context, Redactor redactor, string dir, bool yes, CancellationToken cancellationToken)
    {
        var session = await ServerBackups.OpenAsync(context, redactor, dir, "rollback", cancellationToken).ConfigureAwait(false);
        var folder = session.Folder;
        var stack = session.Stack;
        var pinned = ServerUpgrade.Pinned(session);
        var record = UpgradeFiles.ReadRecord(folder)
            ?? throw UpgradeErrors.RollbackUnavailable("no_upgrade", $"{folder.Dir} holds no upgrade record (upgrade.json).", "Only an upgrade made by orvano server upgrade can be rolled back. A backup can still be restored with sudo orvano server restore.");

        // A rollback cut short goes on from where it stopped.
        var again = UpgradeState.GoingBack(record)
            && (ReleaseVersion.Parse(record.FromVersion) == pinned || ReleaseVersion.Parse(record.ToVersion) == pinned);
        if (record.Status == UpgradeStatuses.RolledBack)
        {
            throw UpgradeErrors.RollbackUnavailable("already_rolled_back", $"the upgrade from {record.FromVersion} to {record.ToVersion} was already rolled back.", $"This server runs {pinned}.");
        }

        if (!again && record.Status is not (UpgradeStatuses.Succeeded or UpgradeStatuses.StartFailed or UpgradeStatuses.Failed))
        {
            throw UpgradeErrors.RollbackUnavailable("no_upgrade", $"the upgrade from {record.FromVersion} to {record.ToVersion} is still {record.Status.Replace('_', ' ')}.",
                $"Finish it with {session.Command("upgrade")} (with the CLI of version {record.ToVersion}); a failed migration rolls back on its own.");
        }

        if (!again && ReleaseVersion.Parse(record.ToVersion) != pinned)
        {
            throw UpgradeErrors.RollbackUnavailable("not_current", $"the last upgrade moved to {record.ToVersion}, but this server pins {pinned}.", "Only the last upgrade can be rolled back.");
        }

        var from = record.FromVersion;
        var to = record.ToVersion;

        // Once the backup is restored, or the old version runs healthy, only the start is left: what was written since stays.
        if (again && ReleaseVersion.Parse(from) == pinned
            && (record.Stage == UpgradeStages.Restored || await stack.OrvanoHealthyOnAsync(from, cancellationToken).ConfigureAwait(false)))
        {
            if (context.DryRun)
            {
                ServerUpgrade.PrintPlan(context, folder, to, from, [stack.UpArguments], [$"start Orvano {from} and wait until it answers /readyz; no backup is restored again"]);
                return;
            }

            using var lockHeld = ServerBackups.Lock(session);
            await FinishAsync(context, session, record, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!again && !UpgradeFiles.HasPrevious(folder, from))
        {
            throw UpgradeErrors.RollbackUnavailable("files_missing", $"{UpgradeFiles.PreviousDir(folder, from)} does not hold the {from} compose.yaml and Caddyfile.", "Restore them from your own copy, or install the old version afresh and restore the backup with sudo orvano server restore.");
        }

        if (record.BackupId is not { } id || !BackupLines.IsBackupId(id))
        {
            throw UpgradeErrors.RollbackUnavailable("backup_missing", "the upgrade record names no backup.", "Restore a backup made by the old version with sudo orvano server restore.");
        }

        if (DateTimeOffset.TryParse(record.BackupExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires) && expires <= context.Host.Time.GetUtcNow())
        {
            throw UpgradeErrors.RollbackUnavailable("backup_expired", $"backup {id} expired on {record.BackupExpiresAt}.", "Restore another backup made by the old version with sudo orvano server restore, if one is kept.");
        }

        // The old version's stack, read from previous/<from>/ (or the folder itself once the files are back).
        var stagedDir = Path.Combine(folder.Dir, UpgradeFiles.StagingFolder, $"rollback-{from}");
        var old = again && ReleaseVersion.Parse(from) == pinned
            ? stack
            : stack.With(Path.Combine(UpgradeFiles.PreviousDir(folder, from), ServerFolder.ComposeFile), Path.Combine(stagedDir, UpgradeFiles.StagedEnvFile));
        string[] verify = ["backup", "verify", id];
        string[] restore = ["backup", "restore", id];
        if (context.DryRun)
        {
            ServerUpgrade.PrintPlan(context, folder, to, from,
                [old.PullArguments, old.RunArguments(verify, null, withDependencies: false), stack.StopOrvanoArguments, stack.RunArguments(restore, null, withDependencies: false), stack.UpArguments],
                [
                    $"verify backup {id} with the {from} image",
                    "ask for the typed word rollback, unless --yes",
                    $"stop orvano, put the {from} compose.yaml and Caddyfile back, pin {ServerEnv.Version}={from} (added settings stay)",
                    $"restore backup {id} as orvano server restore does: a safety backup of the {to} state first",
                    "start the stack and wait until orvano answers /readyz",
                ]);
            return;
        }

        using var held = ServerBackups.Lock(session);
        var stagingRoot = Path.Combine(folder.Dir, UpgradeFiles.StagingFolder);
        try
        {
            if (!ReferenceEquals(old, stack))
            {
                new ServerFolder(context.Host, stagingRoot).EnsureFolder();
                var files = new ServerFolder(context.Host, stagedDir);
                files.EnsureFolder();
                files.Write(UpgradeFiles.StagedEnvFile, Encoding.UTF8.GetBytes(UpgradeFiles.StagedEnv(from, [])), ServerFolder.SecretMode);
            }

            // The owner's override as it is now must fit the old files, checked while nothing has changed (spec 0102, AC-9).
            if (await old.OverrideProblemAsync(from, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                throw UpgradeErrors.RollbackUnavailable("override_invalid", $"{folder.OverridePath} does not work with the {from} compose.yaml: {ServerUpgrade.End(problem)}",
                    $"Change it to fit the old version, or move it out of {folder.Dir} until after the rollback, then run the rollback again.");
            }

            // The old images, and the backup checked by the old image (which changes nothing).
            await old.PullAsync(from, cancellationToken).ConfigureAwait(false);
            await stack.PostgresUpAsync(cancellationToken).ConfigureAwait(false);
            var verifyOutcome = await old.RunBackupCommandAsync(old.RunArguments(verify, null, withDependencies: false), stage => ServerBackups.Progress(context, stage), cancellationToken)
                .ConfigureAwait(false);
            if (verifyOutcome.Failure is { } failure)
            {
                var reason = failure.Reason == "not_found" ? "backup_missing" : failure.Reason == "expired" ? "backup_expired" : "backup_missing";
                throw UpgradeErrors.RollbackUnavailable(reason, $"backup {id} cannot be restored: {BackupLines.Printable(failure.Message ?? failure.Reason ?? "it did not verify")}",
                    "Restore another backup made by the old version with sudo orvano server restore.");
            }

            var verified = ServerBackups.Expect(session, verifyOutcome, ServerJsonContext.Default.BackupVerified, "The backup verify command");

            if (!yes)
            {
                var rerun = session.Command("rollback");
                if (!context.Interactive)
                {
                    throw new CliException("cli.confirmation_required", "A rollback replaces every table and file of this Orvano with the backup taken before the upgrade, so it needs your confirmation.",
                        $"Run {rerun} --yes", ExitCodes.ConfirmationRequired);
                }

                var answer = context.Ask(
                    $"This takes the Orvano in {folder.Dir} back from {to} to {from} by restoring backup {id} (made {BackupLines.Printable(verified.CreatedAt ?? "")}). Everything written since that backup is lost; a safety backup of what is there now is taken first. Type rollback to go on: ");
                if (!string.Equals(answer?.Trim(), "rollback", StringComparison.Ordinal))
                {
                    throw new CliException("cli.confirmation_required", "The rollback was not confirmed. Nothing was changed.", $"Run {rerun} and type rollback, or pass --yes.", ExitCodes.ConfirmationRequired);
                }
            }

            // Steps 2 to 5: stop orvano, the old files and pin, the release record.
            UpgradeFiles.WriteRecord(folder, record with { Stage = UpgradeStages.RollingBack });
            await stack.StopOrvanoAsync(cancellationToken).ConfigureAwait(false);
            if (UpgradeFiles.HasPrevious(folder, from))
            {
                UpgradeFiles.RestorePrevious(folder, from);
            }

            var env = File.ReadAllText(folder.EnvPath);
            folder.Write(ServerFolder.EnvFile, Encoding.UTF8.GetBytes(UpgradeFiles.Rewrite(env, from, [], null)), ServerFolder.SecretMode);
            UpgradeFiles.WriteRelease(folder, from);

            // Step 6: the restore, as orvano server restore runs it.
            context.Output.Notice($"Restoring backup {id} with Orvano {from}. Orvano is stopped until it is done.");
            if (!session.UsesS3)
            {
                await BackupFolder.EnsureAsync(context.Host, session.BackupPath, cancellationToken).ConfigureAwait(false);
            }

            var rerunRestore = session.Command($"restore --backup {id}");
            var outcome = await stack.RunBackupCommandAsync(stack.RunArguments(restore, null, withDependencies: false), stage => ServerBackups.Progress(context, stage), cancellationToken)
                .ConfigureAwait(false);
            if (outcome.Failure is { } restoreFailure)
            {
                var safety = BackupLines.IsBackupId(restoreFailure.SafetyBackupId) ? $" Safety backup: {restoreFailure.SafetyBackupId}." : "";
                throw UpgradeErrors.RollbackFailed($"{BackupLines.Printable(restoreFailure.Message ?? "the restore failed")}{safety}",
                    $"Run {session.Command("rollback")} again to finish it, or restore the backup yourself with {rerunRestore}.");
            }

            var restored = ServerBackups.Parse(outcome, ServerJsonContext.Default.BackupRestored)
                ?? throw UpgradeErrors.RollbackFailed($"the restore stopped with exit code {outcome.ExitCode} and no result.", $"Run {session.Command("rollback")} again to finish it, or restore the backup yourself with {rerunRestore}.");

            // Steps 7 and 8: start, wait, record. From here on a rerun starts orvano and restores nothing.
            record = record with { Stage = UpgradeStages.Restored };
            UpgradeFiles.WriteRecord(folder, record);
            context.Output.Notice($"Restored. Starting Orvano {from}.");
            await FinishAsync(context, session, record, restored, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (Directory.Exists(stagingRoot))
            {
                Directory.Delete(stagingRoot, recursive: true);
            }
        }
    }

    /// <summary>
    /// Starts the old version, waits for it, records the rollback and prints it. <paramref name="restored"/> is null when this
    /// run restored nothing, as an earlier one did or the old version already ran healthy.
    /// </summary>
    private static async Task FinishAsync(CliContext context, ServerBackups.Session session, UpgradeRecord record, BackupRestored? restored, CancellationToken cancellationToken)
    {
        var (from, to) = (record.FromVersion, record.ToVersion);
        var safety = BackupLines.IsBackupId(restored?.SafetyBackupId) ? restored!.SafetyBackupId : null;
        try
        {
            await session.Stack.StartAsync(cancellationToken).ConfigureAwait(false);
            var address = await session.Stack.OrvanoAddressAsync(cancellationToken).ConfigureAwait(false);
            if (address is null || !await new ServerSetup(context, address, session.Redactor).WaitReadyAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new CliException("cli.server_unreachable", $"orvano did not answer /readyz within {ServerSetup.ReadyTimeout.TotalSeconds:0} seconds.", null, ExitCodes.Unavailable);
            }
        }
        catch (CliException e) when (e.Code is "cli.server_start_failed" or "cli.server_unreachable")
        {
            throw UpgradeErrors.RollbackFailed($"backup {record.BackupId} is restored, but Orvano {from} did not start: {e.Message}{(safety is null ? "" : $" Safety backup: {safety}.")}",
                $"A slow start can still recover: check it with {session.Command("status")}. Run {session.Command("rollback")} again to wait once more; it restores nothing again.", stopped: false);
        }

        UpgradeFiles.WriteRecord(session.Folder, UpgradeState.RolledBack(record, context.Host.Time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)));
        var result = new ServerRollbackResult(to, from, record.BackupId!, safety, session.Url);
        context.Output.Result(result, ServerJsonContext.Default.ServerRollbackResult, text =>
        {
            text.WriteLine(restored is null
                ? $"Orvano is back on {from} (from {to}) and running at {session.Url}"
                : $"Orvano is back on {from} (from {to}), with the data of backup {record.BackupId}, and running at {session.Url}");
            text.WriteLine(restored is null ? "  This run restored nothing: Orvano was already back, or an earlier run restored the backup"
                : safety is null ? "  Safety backup: none was taken"
                : $"  Safety backup: {safety} (the {to} state; restore it with Orvano {to} if you need it)");
        });
    }
}
