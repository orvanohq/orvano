using System.CommandLine;
using System.Globalization;
using System.Text;
using Orvano.Cli.Core;
using Orvano.Wire.Ids;
using Orvano.Wire.Versions;

namespace Orvano.Cli.Commands.Server;

/// <summary>The flags of <c>orvano server upgrade</c> (spec 0095, AC-11).</summary>
internal sealed record UpgradeFlags(bool Yes, bool NoRollback, bool ReplaceLocalChanges, TimeSpan MigrateTimeout);

/// <summary>
/// <c>orvano server upgrade</c> (spec 0095, AC-11 to AC-15): moves the server to this CLI's version. The checks come
/// first and change nothing; then, under the folder lock, the new files are staged, the new images pulled and asked
/// for <c>instance status</c>, <c>orvano</c> stops, the old image takes a <c>pre_upgrade</c> backup, the files and pin
/// are swapped, the new image runs <c>instance migrate</c> and the stack starts. <c>upgrade.json</c> says where it is
/// after each step, so a run cut short resumes, and a failed migration rolls back on its own.
/// </summary>
internal static class ServerUpgrade
{
    public static readonly TimeSpan DefaultMigrateTimeout = TimeSpan.FromHours(2);

    private static readonly string[] StatusCommand = ["instance", "status", "--json"];

    public static Task RunAsync(CliContext outer, ParseResult parse, string dir, UpgradeFlags flags, CancellationToken cancellationToken) =>
        ServerBackups.WithRedactorAsync(outer, parse, (context, redactor) => UpgradeAsync(context, redactor, dir, flags, cancellationToken));

    /// <summary>This CLI's version as the upgrade's target, or <c>cli.usage</c> for a development build.</summary>
    public static ReleaseVersion Target(CliContext context) =>
        ReleaseVersion.TryParse(context.Host.Version) is { IsDevelopment: false } target
            ? target
            : throw CliErrors.Usage($"This CLI is a development build ({context.Host.Version}), and no images are published for it.",
                "Install a released CLI (curl -fsSL https://get.orvano.dev | sudo sh -s -- --version <version> --no-init), then run the upgrade.");

    /// <summary>The pinned version in <c>.env</c>.</summary>
    public static ReleaseVersion Pinned(ServerBackups.Session session) =>
        ReleaseVersion.TryParse(session.Env.GetValueOrDefault(ServerEnv.Version))
            ?? throw CliErrors.InputInvalid($"{session.Folder.EnvPath} pins no version Orvano can read ({ServerEnv.Version}).", $"Set {ServerEnv.Version} to the version this server runs, such as {ServerEnv.Version}=0.3.0.");

    private static async Task UpgradeAsync(CliContext context, Redactor redactor, string dir, UpgradeFlags flags, CancellationToken cancellationToken)
    {
        var target = Target(context);
        var session = await ServerBackups.OpenAsync(context, redactor, dir, "upgrade", cancellationToken).ConfigureAwait(false);
        var folder = session.Folder;
        var stack = session.Stack;

        // The folder lock comes before every check, so two runs cannot both pass them (a dry run reads only).
        using var lockHeld = context.DryRun ? null : ServerBackups.Lock(session);
        var current = Pinned(session);
        var to = target.ToString();
        var record = UpgradeFiles.ReadRecord(folder);
        var resume = record is { Status: UpgradeStatuses.Running } && ReleaseVersion.Parse(record.ToVersion) == target;
        var from = resume ? record!.FromVersion : current.ToString();

        // A way back cut short goes on from where it stopped (AC-14).
        if (resume && UpgradeState.GoingBack(record))
        {
            if (context.DryRun)
            {
                PrintPlan(context, folder, from, to, [],
                [
                    record!.Stage == UpgradeStages.Restored
                        ? $"finish the rollback to {from} that did not end: backup {record.BackupId} is restored, and only the start is left"
                        : $"finish the rollback to {from} that did not end: restore backup {record.BackupId} and start the stack; if orvano ran since that backup, leave it alone when it runs healthy, else ask first and take a safety backup",
                ]);
                return;
            }

            await new UpgradeRun(context, session, flags, from, to, record!).ResumeRollBackAsync(current, cancellationToken).ConfigureAwait(false);
            return;
        }

        // The swap writes .env after both files, so a pin that moved means it was cut off before it was recorded.
        if (resume && record!.Stage == UpgradeStages.BackedUp && target == current)
        {
            record = record with { Stage = UpgradeStages.Swapped };
            if (!context.DryRun)
            {
                UpgradeFiles.WriteRelease(folder, to);
                UpgradeFiles.WriteRecord(folder, record);
            }
        }

        // The checks of AC-11, in order; none changes anything.
        if (!resume)
        {
            if (target < current)
            {
                throw UpgradeErrors.Downgrade(current.ToString(), to);
            }

            if (target == current && record is { Status: UpgradeStatuses.StartFailed } failed && !UpgradeState.GoingBack(failed) && ReleaseVersion.Parse(failed.ToVersion) == current)
            {
                await FinishStartAsync(context, session, failed, cancellationToken).ConfigureAwait(false);
                return;
            }

            // An Orvano that runs healthy on the pinned version has ended the last upgrade or rollback, whatever its record says.
            var settled = await UpgradeState.SettleAsync(stack, record, current, context.Host.Time, cancellationToken).ConfigureAwait(false);
            if (!ReferenceEquals(settled, record) && !context.DryRun)
            {
                UpgradeState.Write(folder, settled);
            }

            record = settled;
            if (UpgradeState.IsOpen(record))
            {
                throw UpgradeErrors.Blocked("upgrade_unfinished",
                    $"{UpgradeState.Name(record!)} says {record!.Status.Replace('_', ' ')} at the {record.Stage.Replace('_', ' ')} step.",
                    record.Status == UpgradeStatuses.Running || UpgradeState.GoingBack(record)
                        ? UpgradeState.HowToEnd(folder, record)
                        : record.Status == UpgradeStatuses.Failed
                            ? $"Go back to {record.FromVersion} with {session.Command("rollback")}, which restores backup {record.BackupId}."
                            : $"Check the server with {session.Command("status")}, and go back with {session.Command("rollback")} if it does not recover.");
            }

            if (target == current)
            {
                var already = new ServerUpgradeCurrent(to, true);
                context.Output.Result(already, ServerJsonContext.Default.ServerUpgradeCurrent, text => text.WriteLine($"This server already runs Orvano {to}. Nothing to do."));
                return;
            }
        }

        // A file the cut off swap already replaced is no change of the owner's; its old bytes are in previous/<from>/.
        var half = resume && record!.Stage == UpgradeStages.BackedUp ? UpgradeFiles.HalfSwapped(folder, from) : [];
        List<string> changes = [.. UpgradeFiles.LocalChanges(folder).Except(half)];
        if (changes.Count > 0 && !flags.ReplaceLocalChanges && !(resume && UpgradeStages.AtLeast(record!.Stage, UpgradeStages.Swapped)))
        {
            throw UpgradeErrors.Blocked("local_changes", $"{Join(changes)} in {folder.Dir} changed since Orvano wrote {(changes.Count == 1 ? "it" : "them")}.",
                $"An upgrade replaces {(changes.Count == 1 ? "it" : "them")} with the new version's own. Move your change to {folder.OverridePath ?? Path.Combine(folder.Dir, "compose.override.yaml")}, which every upgrade keeps, or run the upgrade with --replace-local-changes (the old files are kept in {Path.Combine(folder.Dir, UpgradeFiles.PreviousFolder, from)}).");
        }

        // Back to the files the pin still names, so the checks, a new backup and the copy the swap keeps all see the old ones.
        if (half.Count > 0 && !context.DryRun)
        {
            UpgradeFiles.RestorePrevious(folder, from, half);
        }

        // A failed migration rolls back to the old files with the same override, so it must fit those too, before
        // orvano stops (spec 0102, AC-9).
        if (!(resume && UpgradeStages.AtLeast(record!.Stage, UpgradeStages.Swapped))
            && await stack.OverrideProblemAsync(from, cancellationToken).ConfigureAwait(false) is { } misfit)
        {
            throw UpgradeErrors.Blocked("override_invalid", $"{folder.OverridePath} does not work with the {from} compose.yaml, which a failed upgrade goes back to: {End(misfit)}",
                $"Change it to fit both versions, or move it out of {folder.Dir} until after the upgrade, then run the upgrade again.");
        }

        if (!resume)
        {
            var services = await stack.ServicesAsync(cancellationToken).ConfigureAwait(false);
            var waiting = stack.Expected().Where(name => services.FirstOrDefault(s => s.Service == name) is not { Healthy: true }).ToList();
            if (waiting.Count > 0)
            {
                throw UpgradeErrors.Blocked("stack_unhealthy", $"{Join(waiting)} {(waiting.Count == 1 ? "is" : "are")} not running healthy.",
                    $"Start the stack with {session.Command("init")} (safe to run again), check it with {session.Command("status")}, then run the upgrade again.");
            }

            var running = ImageTag(services.First(s => s.Service == "orvano").Image);
            if (running != from)
            {
                throw UpgradeErrors.Blocked("version_mismatch", $"orvano runs the image tag {running ?? "unknown"}, but .env pins {from}.",
                    $"Start the pinned version with {session.Command("init")} (safe to run again), then run the upgrade again.");
            }
        }

        var template = Encoding.UTF8.GetString(ServerAssets.EnvExample);
        var additions = UpgradeFiles.Additions(template, File.ReadAllText(folder.EnvPath));
        foreach (var (name, value) in additions.Where(a => ServerBackups.IsSecretName(a.Name)))
        {
            redactor.Add(value);
        }

        var stagedDir = Path.Combine(folder.Dir, UpgradeFiles.StagingFolder, to);
        var staged = stack.With(Path.Combine(stagedDir, ServerFolder.ComposeFile), Path.Combine(stagedDir, UpgradeFiles.StagedEnvFile));
        if (context.DryRun)
        {
            PrintPlan(context, folder, from, to,
            [
                .. folder.OverridePath is null ? Array.Empty<IReadOnlyList<string>>() : [staged.ConfigArguments],
                staged.PullArguments,
                staged.RunArguments(StatusCommand, null, withDependencies: false),
                stack.StopOrvanoArguments,
                stack.RunArguments(["backup", "create", "--kind", "pre_upgrade"], null, withDependencies: true),
                stack.RunArguments(["instance", "migrate", "--from", from, "--backup", "<backup>"], null, withDependencies: false, "orvano-upgrade-migrate-<id>"),
                stack.UpArguments,
            ],
            [
                $"stage the {to} compose.yaml, Caddyfile and upgrade.env in {stagedDir}{(additions.Count == 0 ? "" : $" (new settings: {string.Join(", ", additions.Select(a => a.Name))})")}",
                .. folder.OverridePath is { } own ? [$"check that {own} works with the {to} compose.yaml; it stays as it is and counts in every step"] : Array.Empty<string>(),
                $"pull the {to} images and run instance status in one: not run in a dry run",
                $"make and remove the Docker network {ServerIpv6.Network} to see whether Docker has IPv6; if not, add {ServerEnv.Ipv6}=false to .env",
                "ask for the typed word upgrade, unless --yes",
                "stop orvano (Caddy answers 502 for the API, functions and server rendered sites until it starts again)",
                $"back up the database and files with the {from} image (kind pre_upgrade)",
                $"keep the old compose.yaml and Caddyfile in {UpgradeFiles.PreviousDir(folder, from)}, write the new ones, set {ServerEnv.Version}={to} in .env",
                "run the database migrations with the new image; if they fail, roll back on their own" + (flags.NoRollback ? " (not with --no-rollback)" : ""),
                "start the stack and wait until every service is healthy and orvano answers /readyz",
            ]);
            return;
        }

        // A server from before IPv6 gets it, unless its Docker refuses; a value already in .env stays (spec 0101, AC-4).
        if (!ServerEnv.Read(File.ReadAllText(folder.EnvPath)).ContainsKey(ServerEnv.Ipv6)
            && !await ServerIpv6.SupportedAsync(context, cancellationToken).ConfigureAwait(false))
        {
            additions = [.. additions, (ServerEnv.Ipv6, "false")];
        }

        var stagingRoot = Path.Combine(folder.Dir, UpgradeFiles.StagingFolder);
        try
        {
            var root = new ServerFolder(context.Host, stagingRoot);
            root.EnsureFolder();
            var files = new ServerFolder(context.Host, stagedDir);
            files.EnsureFolder();
            files.Write(ServerFolder.ComposeFile, ServerAssets.Compose, ServerFolder.SharedMode);
            files.Write(ServerFolder.CaddyFile, ServerAssets.Caddyfile, ServerFolder.SharedMode);
            files.Write(UpgradeFiles.StagedEnvFile, Encoding.UTF8.GetBytes(UpgradeFiles.StagedEnv(to, additions)), ServerFolder.SecretMode);

            // The owner's override must fit the new files, checked while nothing has changed (spec 0102, AC-9).
            if (await staged.OverrideProblemAsync(to, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                throw UpgradeErrors.Blocked("override_invalid", $"{folder.OverridePath} does not work with the {to} compose.yaml: {End(problem)}",
                    $"Change it to fit the new version, or move it out of {folder.Dir} until after the upgrade, then run the upgrade again.");
            }

            // Step 2: the new images, and what the new version says about this database.
            await staged.PullAsync(to, cancellationToken).ConfigureAwait(false);
            await stack.PostgresUpAsync(cancellationToken).ConfigureAwait(false);
            context.Output.Notice($"Asking Orvano {to} about this database.");
            var status = await StatusAsync(context, staged, staged.RunArguments(StatusCommand, null, withDependencies: false), cancellationToken).ConfigureAwait(false)
                ?? throw UpgradeErrors.Failed("status", $"Orvano {to} answered no instance status. Nothing was changed.",
                    $"See what went wrong with docker compose --project-directory {folder.Dir} logs, then run the upgrade again.");
            CheckStatus(session, status, current, target);

            // The confirmation: the typed word upgrade, or --yes; never a prompt without a terminal.
            if (!flags.Yes)
            {
                var rerun = session.Command("upgrade");
                if (!context.Interactive)
                {
                    throw new CliException("cli.confirmation_required", "An upgrade stops Orvano for a few minutes, so it needs your confirmation.", $"Run {rerun} --yes", ExitCodes.ConfirmationRequired);
                }

                var answer = context.Ask(
                    $"This upgrades the Orvano in {folder.Dir} from {from} to {to}. Orvano stops for a few minutes: it takes a backup (kind pre_upgrade) first, then runs the database migrations. A failed migration rolls back on its own, and {session.Command("rollback")} undoes a finished upgrade. Type upgrade to go on: ");
                if (!string.Equals(answer?.Trim(), "upgrade", StringComparison.Ordinal))
                {
                    throw new CliException("cli.confirmation_required", "The upgrade was not confirmed. Nothing was changed.", $"Run {rerun} and type upgrade, or pass --yes.", ExitCodes.ConfirmationRequired);
                }
            }

            var now = context.Host.Time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
            record = resume ? record! : new UpgradeRecord(1, from, to, null, null, UpgradeStages.Checked, UpgradeStatuses.Running, null, now, null, null);
            if (!resume)
            {
                context.Output.Notice("Tip: an upgrade that loses its terminal stops between steps; run it under tmux or screen, and run it again to finish.");
            }

            await new UpgradeRun(context, session, flags, from, to, record).ForwardAsync(additions, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (Directory.Exists(stagingRoot))
            {
                Directory.Delete(stagingRoot, recursive: true);
            }
        }
    }

    /// <summary>The refusals that come from the new image's <c>instance status</c> (AC-11).</summary>
    private static void CheckStatus(ServerBackups.Session session, InstanceStatus status, ReleaseVersion current, ReleaseVersion target)
    {
        var dir = session.Folder.Dir;
        if (status.Database is not { Reachable: true })
        {
            throw UpgradeErrors.Blocked("stack_unhealthy", $"Orvano {target} could not reach the database.", $"Check postgres with docker compose --project-directory {dir} logs postgres, then run the upgrade again.");
        }

        if (status.RestoreUnfinished)
        {
            throw UpgradeErrors.Blocked("restore_unfinished", "a restore did not finish.", $"Finish it with {session.Command("restore")}, or remove its marker with {session.Command("restore --abandon")}.");
        }

        if (status.Backups is { Running: true })
        {
            throw UpgradeErrors.Blocked("backup_running", "a backup or restore is running.", "Wait for it to end, then run the upgrade again.");
        }

        if (status.Disk is { WorkFreeBytes: { } workFree, WorkNeededBytes: { } workNeeded } && workFree < workNeeded)
        {
            throw UpgradeErrors.Blocked("low_disk", $"the backup work folder {Path.Combine(session.BackupPath, "tmp")} has {ServerBackups.Size(workFree)} free and needs {ServerBackups.Size(workNeeded)}.",
                "Free up disk space on the server, then run the upgrade again.");
        }

        if (!session.UsesS3 && status.Disk is { TargetFreeBytes: { } targetFree, EstimateBytes: { } estimate } && targetFree < estimate)
        {
            throw UpgradeErrors.Blocked("low_disk", $"the backup folder {session.BackupPath} has {ServerBackups.Size(targetFree)} free and the backup needs about {ServerBackups.Size(estimate)}.",
                "Free up disk space on the server, or move the backups to a bigger disk (ORVANO_BACKUP_PATH), then run the upgrade again.");
        }

        if (ReleaseVersion.TryParse(status.MinimumUpgradeFrom) is { } minimum && current < minimum)
        {
            throw UpgradeErrors.VersionSkip(current.ToString(), target.ToString(), minimum.ToString());
        }

        if (status.Migrations?.State is "baseline_changed" or "newer_database")
        {
            var schemas = (status.Migrations.Schemas ?? []).Where(s => s.Unknown > 0).Select(s => BackupLines.Printable(s.Schema ?? "")).ToList();
            throw UpgradeErrors.BaselineChanged(current.ToString(), target.ToString(),
                $"the {Join(schemas.Count == 0 ? ["unknown"] : schemas)} schema{(schemas.Count == 1 ? " was" : "s were")} rebuilt or migrated by a newer version ({status.Migrations.State}).");
        }
    }

    /// <summary>Runs <c>instance status</c> and reads its result, or <see langword="null"/> when the image has none.</summary>
    public static async Task<InstanceStatus?> StatusAsync(CliContext context, ServerStack stack, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var outcome = await stack.RunBackupCommandAsync(arguments, stage => ServerBackups.Progress(context, stage), cancellationToken).ConfigureAwait(false);
        return ServerBackups.Parse(outcome, ServerJsonContext.Default.InstanceStatus);
    }

    /// <summary>The tag of an image reference (<c>ghcr.io/orvanohq/orvano:0.4.0</c> → <c>0.4.0</c>), or null.</summary>
    public static string? ImageTag(string? image)
    {
        if (string.IsNullOrEmpty(image))
        {
            return null;
        }

        var name = image.Split('@')[0];
        var colon = name.LastIndexOf(':');
        return colon > name.LastIndexOf('/') ? name[(colon + 1)..] : null;
    }

    /// <summary>A start that failed and is run again with the same CLI: wait for it again, then record it.</summary>
    private static async Task FinishStartAsync(CliContext context, ServerBackups.Session session, UpgradeRecord record, CancellationToken cancellationToken)
    {
        if (context.DryRun)
        {
            PrintPlan(context, session.Folder, record.FromVersion, record.ToVersion, [session.Stack.UpArguments], ["start the stack again and wait until it is healthy, then record the upgrade as done"]);
            return;
        }

        var run = new UpgradeRun(context, session, new UpgradeFlags(true, true, false, DefaultMigrateTimeout), record.FromVersion, record.ToVersion, record);
        await run.StartAsync(null, cancellationToken).ConfigureAwait(false);
    }

    internal static void PrintPlan(CliContext context, ServerFolder folder, string from, string to, IReadOnlyList<IReadOnlyList<string>> commands, IReadOnlyList<string> steps)
    {
        var plan = new ServerUpgradePlan(true, folder.Dir, from, to, [.. commands.Select(c => $"docker {string.Join(' ', c)}")], steps);
        context.Output.Result(plan, ServerJsonContext.Default.ServerUpgradePlan, text =>
        {
            text.WriteLine($"Dry run: nothing was changed. The upgrade from {from} to {to} would run:");
            foreach (var command in plan.Commands)
            {
                text.WriteLine($"  {command}");
            }

            text.WriteLine("Steps:");
            foreach (var step in plan.Steps)
            {
                text.WriteLine($"  {step}");
            }
        });
    }

    /// <summary>A line another program said, ended as a sentence.</summary>
    internal static string End(string sentence) => sentence.EndsWith('.') ? sentence : sentence + ".";

    public static string Join(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        _ => $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}",
    };
}

/// <summary>One upgrade's steps 3 to 8 and its way back (spec 0095, AC-12 to AC-14), each recorded in <c>upgrade.json</c>.</summary>
internal sealed class UpgradeRun(CliContext context, ServerBackups.Session session, UpgradeFlags flags, string from, string to, UpgradeRecord record)
{
    private UpgradeRecord _record = record;

    private ServerFolder Folder => session.Folder;

    private ServerStack Stack => session.Stack;

    private string Now => context.Host.Time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    private void Save(UpgradeRecord record)
    {
        _record = record;
        UpgradeFiles.WriteRecord(Folder, record);
    }

    private void Progress(string stage) => ServerBackups.Progress(context, stage);

    public async Task ForwardAsync(IReadOnlyList<(string Name, string Value)> additions, CancellationToken cancellationToken)
    {
        var previous = File.Exists(Path.Combine(Folder.Dir, UpgradeFiles.RecordFile)) ? File.ReadAllBytes(Path.Combine(Folder.Dir, UpgradeFiles.RecordFile)) : null;
        var resumed = _record.Status == UpgradeStatuses.Running && UpgradeStages.AtLeast(_record.Stage, UpgradeStages.Stopped);

        // Step 3: stop orvano. A kept backup stays good only while nothing could write after it; past the swap it stays the
        // way back to the old version, but no longer one that loses nothing.
        var ranSince = BackupId.TryParse(_record.BackupId, null, out var kept) && UpgradeStages.AtLeast(_record.Stage, UpgradeStages.BackedUp)
            && await Stack.OrvanoRanSinceAsync(kept, cancellationToken).ConfigureAwait(false);
        var keepBackup = _record.BackupId is not null && UpgradeStages.AtLeast(_record.Stage, UpgradeStages.BackedUp)
            && (!ranSince || UpgradeStages.AtLeast(_record.Stage, UpgradeStages.Swapped));
        if (!keepBackup && !session.UsesS3)
        {
            await BackupFolder.EnsureAsync(context.Host, session.BackupPath, cancellationToken).ConfigureAwait(false);
        }

        context.Output.Notice($"Stopping orvano. Orvano {from} is down until {to} starts.");
        await Stack.StopOrvanoAsync(cancellationToken).ConfigureAwait(false);
        if (!keepBackup)
        {
            Save(_record with { Stage = UpgradeStages.Stopped, BackupId = null, BackupExpiresAt = null });
        }

        // Step 4: the pre_upgrade backup, by the old image.
        if (!keepBackup)
        {
            context.Output.Notice($"Backing up Orvano {from} to {session.Location} (kind pre_upgrade).");
            var outcome = await Stack.RunBackupCommandAsync(Stack.RunArguments(["backup", "create", "--kind", "pre_upgrade"], null, withDependencies: true), Progress, cancellationToken)
                .ConfigureAwait(false);
            var created = ServerBackups.Parse(outcome, ServerJsonContext.Default.BackupCreated);
            if (outcome.Failure is not null || created is null || !BackupLines.IsBackupId(created.BackupId))
            {
                var reason = outcome.Failure?.Reason is { Length: > 0 } r ? BackupLines.Printable(r) : "no_result";
                var detail = outcome.Failure?.Message is { Length: > 0 } m ? BackupLines.Printable(m) : $"the backup stopped with exit code {outcome.ExitCode} and no result{(outcome.LastError is null ? "" : $": {outcome.LastError}")}";

                // Nothing was swapped, so nothing is left to finish or to roll back: the record goes, or the last upgrade's comes back.
                if (resumed || previous is null)
                {
                    File.Delete(Path.Combine(Folder.Dir, UpgradeFiles.RecordFile));
                }
                else
                {
                    Folder.Write(UpgradeFiles.RecordFile, previous, ServerFolder.SecretMode);
                }

                context.Output.Notice($"Starting Orvano {from} again.");
                await Stack.StartAsync(cancellationToken).ConfigureAwait(false);
                throw UpgradeErrors.Failed("backup", $"{detail} ({reason}). Orvano {from} runs again; nothing else was changed.",
                    $"Fix what the backup needs (see {session.Command("backup")} and the backup docs), then run the upgrade again.");
            }

            Save(_record with { Stage = UpgradeStages.BackedUp, BackupId = created.BackupId, BackupExpiresAt = created.ExpiresAt is { } at ? BackupLines.Printable(at) : null });
            context.Output.Notice($"Backup {created.BackupId} is done ({ServerBackups.Size(created.TotalBytes)}).");
        }
        else
        {
            context.Output.Notice($"Keeping backup {_record.BackupId}, taken before this upgrade was cut short.");
        }

        // Step 5: the swap.
        if (!UpgradeStages.AtLeast(_record.Stage, UpgradeStages.Swapped))
        {
            UpgradeFiles.SavePrevious(Folder, from);
            Folder.Write(ServerFolder.ComposeFile, ServerAssets.Compose, ServerFolder.SharedMode);
            Folder.Write(ServerFolder.CaddyFile, ServerAssets.Caddyfile, ServerFolder.SharedMode);
            // The settings staged in upgrade.env, so a generated secret is the one the redactor already holds.
            var env = File.ReadAllText(Folder.EnvPath);
            var added = additions;
            var rewritten = UpgradeFiles.Rewrite(env, to, added, $"Added by orvano server upgrade from {from} to {to} on {context.Host.Time.GetUtcNow():yyyy-MM-dd}.");
            Folder.Write(ServerFolder.EnvFile, Encoding.UTF8.GetBytes(rewritten), ServerFolder.SecretMode);
            UpgradeFiles.WriteRelease(Folder, to);
            Save(_record with { Stage = UpgradeStages.Swapped });
            context.Output.Notice(added.Count == 0
                ? $"Wrote the {to} compose.yaml and Caddyfile, and pinned {to} in .env."
                : $"Wrote the {to} compose.yaml and Caddyfile, pinned {to} in .env and added {string.Join(", ", added.Select(a => a.Name))}.");
        }

        // Step 6: the migrations, by the new image.
        int? applied = null;
        if (!UpgradeStages.AtLeast(_record.Stage, UpgradeStages.Migrated))
        {
            var name = $"orvano-upgrade-migrate-{Guid.NewGuid():N}";
            context.Output.Notice($"Running the Orvano {to} database migrations.");
            var outcome = await Stack.RunTimedCommandAsync(
                Stack.RunArguments(["instance", "migrate", "--from", from, "--backup", _record.BackupId!], null, withDependencies: false, name),
                name, flags.MigrateTimeout, Progress, cancellationToken).ConfigureAwait(false);
            var migrated = ServerBackups.Parse(outcome, ServerJsonContext.Default.InstanceMigrated);
            if (outcome.Failure is not null || migrated is null)
            {
                var detail = outcome.Failure is { } failure
                    ? $"{BackupLines.Printable(failure.Message ?? "the migrations failed")} ({BackupLines.Printable(failure.Reason ?? "migration_failed")})."
                    : outcome.ExitCode == ServerStack.TimedOutExitCode
                        ? $"the migrations did not end within {flags.MigrateTimeout.TotalMinutes.ToString("0", CultureInfo.InvariantCulture)} minutes, so they were stopped (no_result)."
                        : $"the migration container stopped with exit code {outcome.ExitCode} and no result{(outcome.LastError is null ? "" : $": {outcome.LastError}")} (no_result).";
                if (keepBackup && ranSince)
                {
                    Save(_record with { Status = UpgradeStatuses.Failed, FailureReason = "migration_failed", FinishedAt = Now });
                    throw UpgradeErrors.Failed("migrate", $"{detail} Orvano ran after backup {_record.BackupId} was taken, so that backup is not restored on its own. Orvano stays stopped.",
                        $"Go back to {from} with {session.Command("rollback")}, which asks first, takes a safety backup of what is there now and restores backup {_record.BackupId}.");
                }

                if (flags.NoRollback)
                {
                    Save(_record with { Status = UpgradeStatuses.Failed, FailureReason = "migration_failed", FinishedAt = Now });
                    throw UpgradeErrors.Failed("migrate", $"{detail} Orvano stays stopped, as --no-rollback asked.",
                        $"Go back to {from} with {session.Command("rollback")}, which restores backup {_record.BackupId}.");
                }

                await RollBackAsync(detail, cancellationToken).ConfigureAwait(false);
                return;
            }

            applied = migrated.MigrationsApplied;
            Save(_record with { Stage = UpgradeStages.Migrated });
        }

        // Steps 7 and 8: start, wait, record.
        await StartAsync(applied, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Step 7 and 8: start the stack, wait for it, record the upgrade and print the result.</summary>
    /// <remarks><paramref name="applied"/> is null when the migrations ran in an earlier run, which did not keep the count.</remarks>
    public async Task StartAsync(int? applied, CancellationToken cancellationToken)
    {
        context.Output.Notice($"Starting Orvano {to}.");
        try
        {
            await Stack.StartAsync(cancellationToken).ConfigureAwait(false);
            var address = await Stack.OrvanoAddressAsync(cancellationToken).ConfigureAwait(false);
            if (address is null || !await new ServerSetup(context, address, session.Redactor).WaitReadyAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new CliException("cli.server_unreachable", $"orvano did not answer /readyz within {ServerSetup.ReadyTimeout.TotalSeconds:0} seconds.", null, ExitCodes.Unavailable);
            }
        }
        catch (CliException e) when (e.Code is "cli.server_start_failed" or "cli.server_unreachable")
        {
            Save(_record with { Stage = UpgradeStages.Migrated, Status = UpgradeStatuses.StartFailed, FinishedAt = Now });
            throw UpgradeErrors.Failed("start", $"{e.Message} The database is migrated to {to}.",
                $"A slow start can still recover: check it with {session.Command("status")}. Run {session.Command("upgrade")} again to wait once more, or go back to {from} with {session.Command("rollback")} (writes since the backup are lost).");
        }

        Save(_record with { Stage = UpgradeStages.Started, Status = UpgradeStatuses.Succeeded, FailureReason = null, FinishedAt = Now });
        var result = new ServerUpgradeResult(from, to, _record.BackupId, _record.BackupExpiresAt, applied, session.Command("rollback"));
        context.Output.Result(result, ServerJsonContext.Default.ServerUpgradeResult, text =>
        {
            text.WriteLine($"Orvano is upgraded from {from} to {to} and running at {session.Url}");
            if (applied is { } count)
            {
                text.WriteLine($"  Migrations applied: {count.ToString(CultureInfo.InvariantCulture)}");
            }

            text.WriteLine($"  Backup before the upgrade: {result.BackupId}{(result.BackupExpiresAt is null ? "" : $" (kept until {result.BackupExpiresAt})")}");
            text.WriteLine($"Undo it with {result.RollbackCommand} while that backup is kept. Everything written after the upgrade is lost then.");
        });
    }

    /// <summary>
    /// The automatic way back after a failed migration (AC-13): the old files and pin, then the old image restores the
    /// <c>pre_upgrade</c> backup without a safety backup, the stack starts, and the record says <c>rolled_back</c>.
    /// </summary>
    private Task RollBackAsync(string why, CancellationToken cancellationToken) => RollBackAsync(why, ranSince: false, cancellationToken);

    /// <summary>
    /// A way back that did not end, run again (AC-14). An orvano that runs healthy is left alone; after the restore only the
    /// start is left; and before it, a backup older than what orvano wrote since is restored only after a question and behind
    /// a safety backup.
    /// </summary>
    public async Task ResumeRollBackAsync(ReleaseVersion pinned, CancellationToken cancellationToken)
    {
        const string Why = "the migrations failed in an earlier run, whose rollback did not end.";
        var id = BackupId.TryParse(_record.BackupId, null, out var parsed) ? parsed
            : throw UpgradeErrors.RollbackFailed("the upgrade record names no backup.", $"Restore one made by Orvano {from} with {session.Command("restore")}.", stopped: false);
        var settled = await UpgradeState.SettleAsync(Stack, _record, pinned, context.Host.Time, cancellationToken).ConfigureAwait(false);
        if (settled is { Status: UpgradeStatuses.Succeeded })
        {
            // Someone started the new version by hand, and its own start ran the migrations.
            Save(settled);
            var already = new ServerUpgradeCurrent(to, true);
            context.Output.Result(already, ServerJsonContext.Default.ServerUpgradeCurrent, text => text.WriteLine($"This server already runs Orvano {to}. The upgrade is done, and nothing was rolled back."));
            return;
        }

        if (_record.Stage == UpgradeStages.RollingBack && ReferenceEquals(settled, _record))
        {
            var ranSince = await Stack.OrvanoRanSinceAsync(id, cancellationToken).ConfigureAwait(false);
            if (ranSince && !flags.Yes)
            {
                ConfirmRestore(id);
            }

            await RollBackAsync(Why, ranSince, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (ReleaseVersion.Parse(from) != pinned)
        {
            PutOldFilesBack();
        }

        await FinishRollBackAsync(Why, "This run restored nothing.", cancellationToken).ConfigureAwait(false);
    }

    private void ConfirmRestore(BackupId id)
    {
        var rerun = session.Command("upgrade");
        var wait = $"Orvano ran after backup {id} was taken, so restoring it loses what was written since. If orvano is still starting, wait and check it with {session.Command("status")}";
        if (!context.Interactive)
        {
            throw new CliException("cli.confirmation_required", $"{wait}; finishing the rollback needs your confirmation.", $"Run {rerun} --yes", ExitCodes.ConfirmationRequired);
        }

        var answer = context.Ask($"{wait}. Finishing the rollback to {from} replaces every table and file with that backup; a safety backup of what is there now is taken first. Type rollback to go on: ");
        if (!string.Equals(answer?.Trim(), "rollback", StringComparison.Ordinal))
        {
            throw new CliException("cli.confirmation_required", "The rollback was not confirmed. Nothing was changed.", $"Run {rerun} and type rollback, or pass --yes.", ExitCodes.ConfirmationRequired);
        }
    }

    private async Task RollBackAsync(string why, bool ranSince, CancellationToken cancellationToken)
    {
        var id = _record.BackupId!;
        var again = $"Run {session.Command("upgrade")} again to finish the rollback";
        Save(_record with { Stage = UpgradeStages.RollingBack });
        context.Output.Notice($"Rolling back to Orvano {from}: {why}");
        string? safety;
        try
        {
            await Stack.StopOrvanoAsync(cancellationToken).ConfigureAwait(false);
            PutOldFilesBack();
            await Stack.PostgresUpAsync(cancellationToken).ConfigureAwait(false);
            string[] restore = ["backup", "restore", id, .. ranSince ? Array.Empty<string>() : ["--skip-safety-backup"]];
            var outcome = await Stack.RunBackupCommandAsync(Stack.RunArguments(restore, null, withDependencies: false), Progress, cancellationToken).ConfigureAwait(false);
            var restored = ServerBackups.Parse(outcome, ServerJsonContext.Default.BackupRestored);
            if (outcome.Failure is not null || restored is null)
            {
                var detail = outcome.Failure?.Message is { Length: > 0 } m ? BackupLines.Printable(m) : $"the restore stopped with exit code {outcome.ExitCode} and no result.";
                throw UpgradeErrors.RollbackFailed($"restoring backup {id} with Orvano {from} failed: {detail}", $"{again}, or restore it yourself with {session.Command($"restore --backup {id} --yes")}.");
            }

            safety = BackupLines.IsBackupId(restored.SafetyBackupId) ? restored.SafetyBackupId : null;
            Save(_record with { Stage = UpgradeStages.Restored });
        }
        catch (CliException e) when (e.Code is "cli.server_start_failed" or "cli.docker_unavailable")
        {
            throw UpgradeErrors.RollbackFailed(e.Message, $"{again}. Backup {id} holds the database as it was before the upgrade.");
        }

        await FinishRollBackAsync(why, !ranSince ? $"It has the database as it was before the upgrade (nothing is lost: orvano was stopped since backup {id})."
            : $"It has the database of backup {id}. {(safety is null ? "No safety backup was taken now: an earlier run of this restore had begun." : $"What was there before is in safety backup {safety}.")}",
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The old files, pin and release record. Without the old files the old images would start on the new compose.yaml: stop instead.</summary>
    private void PutOldFilesBack()
    {
        if (!UpgradeFiles.HasPrevious(Folder, from))
        {
            throw UpgradeErrors.RollbackFailed($"{UpgradeFiles.PreviousDir(Folder, from)} does not hold the {from} compose.yaml and Caddyfile, so they cannot be put back.",
                $"Put the {from} compose.yaml and Caddyfile into {UpgradeFiles.PreviousDir(Folder, from)}, then run {session.Command("upgrade")} again to finish the rollback. Backup {_record.BackupId} holds the database as it was before the upgrade.");
        }

        UpgradeFiles.RestorePrevious(Folder, from);
        var env = File.ReadAllText(Folder.EnvPath);
        Folder.Write(ServerFolder.EnvFile, Encoding.UTF8.GetBytes(UpgradeFiles.Rewrite(env, from, [], null)), ServerFolder.SecretMode);
        UpgradeFiles.WriteRelease(Folder, from);
    }

    /// <summary>The end of the way back: start the stack, record it, and say the upgrade failed.</summary>
    private async Task FinishRollBackAsync(string why, string data, CancellationToken cancellationToken)
    {
        // From here on a rerun starts orvano and nothing else, whatever this start does.
        Save(_record with { Stage = UpgradeStages.Restored });
        try
        {
            await Stack.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (CliException e) when (e.Code is "cli.server_start_failed" or "cli.docker_unavailable")
        {
            throw UpgradeErrors.RollbackFailed($"backup {_record.BackupId} is restored, but Orvano {from} did not start: {e.Message}",
                $"A slow start can still recover: check it with {session.Command("status")}. Run {session.Command("upgrade")} again to wait once more; it restores nothing again.", stopped: false);
        }

        Save(UpgradeState.RolledBack(_record, Now));
        throw UpgradeErrors.Failed("migrate", $"{why} Orvano {from} runs again. {data}",
            $"Look at what failed with docker compose --project-directory {Folder.Dir} logs, and report it at {CliText.FeedbackUrl} before you try {to} again.");
    }
}
