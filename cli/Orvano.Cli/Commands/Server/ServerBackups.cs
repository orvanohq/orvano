using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Orvano.Cli.Core;
using Orvano.Wire.Versions;

namespace Orvano.Cli.Commands.Server;

/// <summary>The flags of <c>orvano server restore</c> (spec 0092, AC-16).</summary>
internal sealed record RestoreFlags(string? Backup, string? From, bool IntoEmpty, bool Abandon, bool Yes);

/// <summary>
/// <c>orvano server backup</c>, <c>backups</c> and <c>restore</c> (spec 0092, AC-16): each runs the matching command of the
/// <c>orvano</c> image (AC-14, AC-15) through <see cref="ServerStack"/>'s argument lists, in the running <c>orvano</c>
/// (<c>exec</c>) or a one off container of it (<c>run --rm</c>). Like <c>server init</c> they need root on Linux, and every
/// line they print and every error pass the run's <see cref="Redactor"/>, which holds each secret of <c>.env</c>.
/// </summary>
internal static class ServerBackups
{
    private static readonly string[] SourceArgument = ["--source", ServerStack.SourceMount];

    public static Task BackupAsync(CliContext outer, ParseResult parse, string dir, CancellationToken cancellationToken) =>
        WithRedactorAsync(outer, parse, (context, redactor) => RunBackupAsync(context, redactor, dir, cancellationToken));

    public static Task ListAsync(CliContext outer, ParseResult parse, string dir, string? from, CancellationToken cancellationToken) =>
        WithRedactorAsync(outer, parse, (context, redactor) => RunListAsync(context, redactor, dir, from, cancellationToken));

    public static Task RestoreAsync(CliContext outer, ParseResult parse, string dir, RestoreFlags flags, CancellationToken cancellationToken) =>
        WithRedactorAsync(outer, parse, (context, redactor) => RunRestoreAsync(context, redactor, dir, flags, cancellationToken));

    internal static async Task WithRedactorAsync(CliContext outer, ParseResult parse, Func<CliContext, Redactor, Task> body)
    {
        var redactor = new Redactor();
        await using var output = redactor.Wrap(outer.Host.Out);
        await using var error = redactor.Wrap(outer.Host.Error);
        var context = new CliContext(outer.Host with { Out = output, Error = error }, parse);
        try
        {
            await body(context, redactor).ConfigureAwait(false);
        }
        catch (CliException e)
        {
            throw redactor.Clean(e);
        }
    }

    // ---- The server folder ---------------------------------------------------------------------------------------

    internal sealed record Session(CliContext Context, ServerFolder Folder, Dictionary<string, string> Env, ServerStack Stack, Redactor Redactor)
    {
        public string BackupPath => BackupFolder.Resolve(Folder, Env);

        public bool UsesS3 => string.Equals(Env.GetValueOrDefault("ORVANO_BACKUP_TARGET")?.Trim(), "s3", StringComparison.Ordinal);

        /// <summary>Where the backups are, as people see it: the host folder, or <c>s3://bucket/prefix</c>.</summary>
        public string Location => UsesS3
            ? $"s3://{Env.GetValueOrDefault("ORVANO_BACKUP_S3_BUCKET")}/{Env.GetValueOrDefault("ORVANO_BACKUP_S3_PREFIX")}"
            : BackupPath;

        public string Url
        {
            get
            {
                // A rollback can bring back files from before the setting (spec 0105): .env keeps it, and nothing reads it.
                var knowsConsole = File.Exists(Folder.ComposePath) && File.ReadAllText(Folder.ComposePath).Contains(ServerEnv.ConsoleDomain, StringComparison.Ordinal);
                var origin = knowsConsole && ServerEnv.ConsoleOrigin(Env) is { } console ? console
                    : Env.GetValueOrDefault("ORVANO_PUBLIC_URL") is { Length: > 0 } publicUrl
                    ? publicUrl.TrimEnd('/')
                    : $"https://{(Env.GetValueOrDefault(ServerEnv.Domain) is { Length: > 0 } domain ? domain : ServerSetup.LocalHost)}";
                return $"{origin}/console/";
            }
        }

        /// <summary>The command again, with <c>--dir</c> only when it is not the default.</summary>
        public string Command(string rest) => Folder.Command(rest);

        /// <summary><see cref="Command(string)"/> with the <c>--from</c> the backups were read from, when one was given.</summary>
        public string Command(string rest, string? source) => Command(source is null ? rest : $"{rest} --from {source}");
    }

    /// <summary>
    /// The checks every command shares: Linux, the folder (no link), its <c>.env</c> (root only), then Docker. Every value
    /// of <c>.env</c> whose name marks a secret joins the redactor before anything runs.
    /// </summary>
    internal static async Task<Session> OpenAsync(CliContext context, Redactor redactor, string dirFlag, string command, CancellationToken cancellationToken)
    {
        var host = context.Host;
        if (!Path.IsPathFullyQualified(dirFlag))
        {
            throw CliErrors.Usage($"--dir {dirFlag} is not an absolute path.", $"Pass the folder orvano server init set up, such as --dir {ServerFolder.DefaultDir}.");
        }

        if (host.Os != "linux")
        {
            throw BackupErrors.Unsupported(command, host.Os, dirFlag);
        }

        var folder = new ServerFolder(host, Path.TrimEndingDirectorySeparator(Path.GetFullPath(dirFlag)));
        folder.RefuseLinks();
        string text;
        try
        {
            text = File.ReadAllText(folder.EnvPath);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw BackupErrors.NotSetUp(folder.Dir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw BackupErrors.NeedsRoot(command, folder.Dir);
        }

        var env = ServerEnv.Read(text);
        foreach (var (name, value) in env)
        {
            if (IsSecretName(name))
            {
                redactor.Add(value);
                foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    redactor.Add(part);
                }
            }
        }

        // A status only reads, and stays readable whatever .env says.
        if (command != "status")
        {
            BackupFolder.RefuseShared(folder, env);
        }

        await DockerChecks.CheckAsync(host, $"orvano server {command}", server: true, cancellationToken).ConfigureAwait(false);
        return new Session(context, folder, env, new ServerStack(context, folder, redactor), redactor);
    }

    /// <summary>Whether a <c>.env</c> name holds a secret: a password, a secret, a token or a key (master, S3, DNS).</summary>
    public static bool IsSecretName(string name) =>
        name.Contains("PASSWORD", StringComparison.Ordinal) || name.Contains("SECRET", StringComparison.Ordinal)
        || name.Contains("TOKEN", StringComparison.Ordinal) || name.Contains("KEY", StringComparison.Ordinal);

    /// <summary><c>--from</c>: an absolute folder that exists, with no <c>:</c> or <c>,</c>, which a mount would misread.</summary>
    private static string? Source(string? from)
    {
        if (from is null)
        {
            return null;
        }

        if (!Path.IsPathFullyQualified(from))
        {
            throw CliErrors.Usage($"--from {from} is not an absolute path.", "Pass the folder that holds the bkp_... folders, such as --from /root/old-backups.");
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(from));
        if (full.Contains(':', StringComparison.Ordinal) || full.Contains(',', StringComparison.Ordinal))
        {
            throw CliErrors.InputInvalid($"--from {full} holds a : or a , which a Docker mount cannot take.", "Move the backups to a folder whose path has neither, then run the command again.");
        }

        if (!Directory.Exists(full))
        {
            throw CliErrors.InputInvalid($"--from {full} is not a folder.", "Pass the folder that holds the bkp_... folders.");
        }

        return full;
    }

    internal static void Progress(CliContext context, string stage) => context.Output.Notice($"  {BackupLines.StageText(stage)}");

    /// <summary>The result of a command that changes nothing on the host, or its failure as <c>cli.backup_&lt;reason&gt;</c>.</summary>
    internal static T Expect<T>(Session session, BackupOutcome outcome, JsonTypeInfo<T> typeInfo, string what, string? source = null)
        where T : class
    {
        if (outcome.Failure is { } failure)
        {
            throw BackupErrors.Failed(failure, session.Folder.Dir, session.Command("backups", source));
        }

        return Parse(outcome, typeInfo) ?? throw BackupErrors.NoAnswer(what, outcome.LastError, outcome.ExitCode, session.Folder.Dir);
    }

    internal static T? Parse<T>(BackupOutcome outcome, JsonTypeInfo<T> typeInfo)
        where T : class
    {
        if (outcome.ExitCode != 0 || outcome.Result is not { } result)
        {
            return null;
        }

        try
        {
            return result.Deserialize(typeInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ---- orvano server backup ------------------------------------------------------------------------------------

    private static async Task RunBackupAsync(CliContext context, Redactor redactor, string dir, CancellationToken cancellationToken)
    {
        var session = await OpenAsync(context, redactor, dir, "backup", cancellationToken).ConfigureAwait(false);
        var stack = session.Stack;
        string[] command = ["backup", "create", "--kind", "manual"];
        var running = await stack.OrvanoRunningAsync(cancellationToken).ConfigureAwait(false);

        // A container of its own, which reads .env as it is now: the running orvano keeps the settings it started with, and
        // takes no exec while it restarts. With orvano stopped it starts postgres first, as the backup reads the database.
        var arguments = stack.RunArguments(command, null, withDependencies: !running);
        if (context.DryRun)
        {
            PrintPlan(context, session, null, [arguments],
            [
                session.UsesS3 ? $"back up the database and files to {session.Location}" : $"make {session.BackupPath} when missing (0700, owner uid {BackupFolder.Owner}), then back up the database and files into it",
            ]);
            return;
        }

        if (!session.UsesS3)
        {
            await BackupFolder.EnsureAsync(context.Host, session.BackupPath, cancellationToken).ConfigureAwait(false);
        }

        context.Output.Notice(running ? $"Backing up Orvano to {session.Location}." : $"Orvano is stopped, so a one off container backs it up to {session.Location}.");
        var outcome = await stack.RunBackupCommandAsync(arguments, stage => Progress(context, stage), cancellationToken).ConfigureAwait(false);
        var created = Expect(session, outcome, ServerJsonContext.Default.BackupCreated, "The backup command");
        if (!BackupLines.IsBackupId(created.BackupId))
        {
            throw BackupErrors.NoAnswer("The backup command", "its result named no backup ID", outcome.ExitCode, session.Folder.Dir);
        }

        var result = new ServerBackupResult(created.BackupId, created.Status is { Length: > 0 } status ? BackupLines.Printable(status) : "succeeded", created.TotalBytes);
        context.Output.Result(result, ServerJsonContext.Default.ServerBackupResult, text =>
        {
            text.WriteLine($"Backup {result.BackupId} is done ({Size(result.TotalBytes)}).");
            text.WriteLine($"  Location: {session.Location}");
            text.WriteLine($"Restore it with: {session.Command($"restore --backup {result.BackupId}")}");
        });
    }

    // ---- orvano server backups -----------------------------------------------------------------------------------

    private static async Task RunListAsync(CliContext context, Redactor redactor, string dir, string? from, CancellationToken cancellationToken)
    {
        var session = await OpenAsync(context, redactor, dir, "backups", cancellationToken).ConfigureAwait(false);
        var source = Source(from);
        var location = source ?? session.Location;

        // A local folder that is not there holds nothing; Compose would make it as root, so nothing runs.
        IReadOnlyList<BackupEntry> backups = source is null && !session.UsesS3 && !Directory.Exists(session.BackupPath)
            ? []
            : await ListBackupsAsync(session, source, cancellationToken).ConfigureAwait(false);
        var result = new ServerBackupsResult(location, backups);
        context.Output.Result(result, ServerJsonContext.Default.ServerBackupsResult, text => PrintList(text, session, source, result));
    }

    /// <summary><c>backup list</c>, newest first by <c>created_at</c>, every entry checked and made printable.</summary>
    private static async Task<IReadOnlyList<BackupEntry>> ListBackupsAsync(Session session, string? source, CancellationToken cancellationToken)
    {
        var stack = session.Stack;
        string[] command = ["backup", "list", .. source is null ? [] : SourceArgument];
        var arguments = stack.RunArguments(command, source, withDependencies: false);
        var outcome = await stack.RunBackupCommandAsync(arguments, stage => Progress(session.Context, stage), cancellationToken).ConfigureAwait(false);
        var listed = Expect(session, outcome, ServerJsonContext.Default.BackupListed, "The backup list command", source);
        return [.. (listed.Backups ?? []).Where(b => BackupLines.IsBackupId(b?.Id)).Select(b => b with
        {
            Kind = BackupLines.Printable(b.Kind ?? ""),
            CreatedAt = BackupLines.Printable(b.CreatedAt ?? ""),
            OrvanoVersion = b.OrvanoVersion is null ? null : BackupLines.Printable(b.OrvanoVersion),
            Reason = b.Reason is null ? null : BackupLines.Printable(b.Reason),
        }).OrderByDescending(b => Created(b.CreatedAt)).ThenByDescending(b => b.Id, StringComparer.Ordinal)];
    }

    private static DateTimeOffset Created(string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : DateTimeOffset.MinValue;

    private static void PrintList(TextWriter text, Session session, string? source, ServerBackupsResult result)
    {
        var usable = result.Backups.Where(b => b.Usable).ToList();
        if (usable.Count == 0)
        {
            text.WriteLine($"No backup in {result.Location} can be restored here.");
        }
        else
        {
            var rows = usable.Select(b => new[] { b.Id, b.Kind, b.CreatedAt, b.OrvanoVersion ?? "", Size(b.TotalBytes) }).ToList();
            string[] header = ["ID", "KIND", "CREATED", "VERSION", "SIZE"];
            var widths = header.Select((h, i) => Math.Max(h.Length, rows.Max(r => r[i].Length))).ToArray();
            text.WriteLine(string.Join("  ", header.Select((h, i) => h.PadRight(widths[i]))).TrimEnd());
            foreach (var row in rows)
            {
                text.WriteLine(string.Join("  ", row.Select((cell, i) => cell.PadRight(widths[i]))).TrimEnd());
            }
        }

        foreach (var backup in result.Backups.Where(b => !b.Usable))
        {
            text.WriteLine($"Cannot be restored here: {backup.Id} ({backup.Kind}, {backup.CreatedAt}): {UnusableText(backup.Reason)}");
        }

        if (usable.Count > 0)
        {
            text.WriteLine($"Restore one with: {session.Command($"restore --backup {usable[0].Id}", source)}");
        }
    }

    private static string UnusableText(string? reason) => reason switch
    {
        "key_missing" => "it was made under a master key this .env does not hold",
        "newer_version" => "a newer Orvano made it; install that version to restore it",
        "verify_failed" => "it is damaged or was changed",
        null or "" => "no reason given",
        _ => reason,
    };

    // ---- orvano server restore -----------------------------------------------------------------------------------

    private static async Task RunRestoreAsync(CliContext context, Redactor redactor, string dir, RestoreFlags flags, CancellationToken cancellationToken)
    {
        if (flags.Abandon && (flags.Backup is not null || flags.From is not null || flags.IntoEmpty))
        {
            throw CliErrors.Usage("--abandon restores nothing, so it takes no --backup, --from or --into-empty.", $"Run {ServerFolder.Command("restore --abandon", dir)} on its own.");
        }

        if (flags.Backup is { } named && !BackupLines.IsBackupId(named))
        {
            throw CliErrors.Usage($"--backup {named} is not a backup ID.", $"Pass an ID such as bkp_01jf...; list them with {ServerFolder.Command("backups", dir)}.");
        }

        var session = await OpenAsync(context, redactor, dir, "restore", cancellationToken).ConfigureAwait(false);
        if (flags.Abandon)
        {
            await AbandonAsync(session, cancellationToken).ConfigureAwait(false);
            return;
        }

        var stack = session.Stack;
        var source = Source(flags.From);
        string[] sourceArguments = source is null ? [] : SourceArgument;

        // 1. The backup: the one named, or the newest usable one, shown before anything else happens.
        var id = flags.Backup;
        if (id is null)
        {
            var where = source ?? session.Location;
            IReadOnlyList<BackupEntry> backups = source is null && !session.UsesS3 && !Directory.Exists(session.BackupPath)
                ? []
                : await ListBackupsAsync(session, source, cancellationToken).ConfigureAwait(false);
            var newest = backups.FirstOrDefault(b => b.Usable) ?? throw BackupErrors.NoUsableBackup(where, backups.Count, session.Command("backups", source));
            id = newest.Id;
            context.Output.Notice($"The newest backup you can restore is {newest.Id} ({newest.Kind}, made {newest.CreatedAt} by Orvano {newest.OrvanoVersion}, {Size(newest.TotalBytes)}).");
        }

        // 2. Verify it (AC-14), which changes nothing.
        string[] verify = ["backup", "verify", id, .. sourceArguments];
        var verifyArguments = stack.RunArguments(verify, source, withDependencies: false);
        var verifyOutcome = await stack.RunBackupCommandAsync(verifyArguments, stage => Progress(context, stage), cancellationToken).ConfigureAwait(false);
        var verified = Expect(session, verifyOutcome, ServerJsonContext.Default.BackupVerified, "The backup verify command", source);

        string[] restore = ["backup", "restore", id, .. sourceArguments, .. flags.IntoEmpty ? ["--into-empty"] : Array.Empty<string>()];
        var restoreArguments = stack.RunArguments(restore, source, withDependencies: false, ServerStack.RestoreName);
        var rerun = session.Command($"restore --backup {id}{(source is null ? "" : $" --from {source}")}{(flags.IntoEmpty ? " --into-empty" : "")}");
        if (context.DryRun)
        {
            PrintPlan(context, session, id, [stack.PostgresUpArguments, stack.StopOrvanoArguments, restoreArguments, stack.UpArguments],
            [
                $"backup {id} passed verify ({BackupLines.Printable(verified.Kind ?? "")}, made {BackupLines.Printable(verified.CreatedAt ?? "")} by Orvano {BackupLines.Printable(verified.OrvanoVersion ?? "")})",
                "ask for the typed word restore, unless --yes",
                $"make {session.BackupPath} when missing (0700, owner uid {BackupFolder.Owner})",
                "start postgres, stop orvano, then restore in a one off orvano container: a safety backup first, then the database and the files",
                "start the stack and wait until orvano answers /readyz",
            ]);
            return;
        }

        // 3. The confirmation: the typed word restore, or --yes; never a prompt without a terminal.
        if (!flags.Yes)
        {
            if (!context.Interactive)
            {
                throw BackupErrors.Confirmation(rerun);
            }

            var answer = context.Ask(
                $"This replaces every table and file of the Orvano in {session.Folder.Dir} with backup {id} ({BackupLines.Printable(verified.Kind ?? "")}, made {BackupLines.Printable(verified.CreatedAt ?? "")}). Orvano stops until it is done, and a safety backup of what is there now is taken first. Type restore to go on: ");
            if (!string.Equals(answer?.Trim(), "restore", StringComparison.Ordinal))
            {
                throw BackupErrors.Confirmation(rerun);
            }
        }

        // 4. The restore (AC-15) in a one off container, with orvano stopped; a failure leaves it stopped.
        using var held = Lock(session);
        await BackupFolder.EnsureAsync(context.Host, session.BackupPath, cancellationToken).ConfigureAwait(false);
        await stack.PostgresUpAsync(cancellationToken).ConfigureAwait(false);
        await stack.StopOrvanoAsync(cancellationToken).ConfigureAwait(false);
        context.Output.Notice($"Restoring backup {id}. Orvano is stopped until it is done.");
        var outcome = await stack.RunRestoreAsync(restore, source, stage => Progress(context, stage), cancellationToken).ConfigureAwait(false);
        if (outcome.Failure is { } failure)
        {
            throw BackupErrors.RestoreFailed(failure, rerun, session.Folder.Dir, session.Command("backups", source));
        }

        var restored = Parse(outcome, ServerJsonContext.Default.BackupRestored);
        if (restored is null)
        {
            var why = $"The restore container stopped with exit code {outcome.ExitCode} and no result{(outcome.LastError is null ? "." : $": {outcome.LastError}")}";
            throw BackupErrors.RestoreFailed(new BackupFailure("restore_failed", why, null), rerun, session.Folder.Dir, session.Command("backups", source));
        }

        // 5. Start the stack and wait for /readyz, as server init does.
        context.Output.Notice("Restored. Starting Orvano.");
        await stack.StartAsync(cancellationToken).ConfigureAwait(false);
        var address = await stack.OrvanoAddressAsync(cancellationToken).ConfigureAwait(false);
        if (address is null || !await new ServerSetup(context, address, redactor).WaitReadyAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new CliException("cli.server_unreachable",
                $"Backup {id} is restored, but orvano did not answer /readyz within {ServerSetup.ReadyTimeout.TotalSeconds:0} seconds.",
                $"See what went wrong with docker compose --project-directory {session.Folder.Dir} logs orvano.", ExitCodes.Unavailable);
        }

        await SettleUpgradeAsync(session, cancellationToken).ConfigureAwait(false);
        var safety = BackupLines.IsBackupId(restored.SafetyBackupId) ? restored.SafetyBackupId : null;
        var result = new ServerRestoreResult(id, safety, Printable(restored.BackupVersion), Printable(restored.OrvanoVersion), session.Url);
        context.Output.Result(result, ServerJsonContext.Default.ServerRestoreResult, text =>
        {
            text.WriteLine($"Restored backup {result.BackupId} (made by Orvano {result.BackupVersion}) into Orvano {result.OrvanoVersion}.");
            text.WriteLine(safety is null
                ? "  Safety backup: none was taken (a server not claimed yet, or a restore run again)"
                : $"  Safety backup: {safety} (the instance as it was; go back with {session.Command($"restore --backup {safety}")})");
            text.WriteLine($"Orvano is running at {result.Url}");
        });
    }

    /// <summary>
    /// After a restore that ended with orvano running (spec 0095, AC-14): an upgrade or a rollback that did not end is over,
    /// so no later run of it restores its own backup over this one.
    /// </summary>
    private static async Task SettleUpgradeAsync(Session session, CancellationToken cancellationToken)
    {
        UpgradeRecord? record;
        try
        {
            record = UpgradeFiles.ReadRecord(session.Folder);
        }
        catch (CliException)
        {
            // A file nobody can read says nothing that could be ended, and the restore itself is done.
            return;
        }

        if (!UpgradeState.IsOpen(record) || ReleaseVersion.TryParse(session.Env.GetValueOrDefault(ServerEnv.Version)) is not { } pinned)
        {
            return;
        }

        var settled = await UpgradeState.SettleAsync(session.Stack, record, pinned, session.Context.Host.Time, cancellationToken).ConfigureAwait(false);
        if (!ReferenceEquals(settled, record))
        {
            UpgradeState.Write(session.Folder, settled);
            session.Context.Output.Notice($"{UpgradeState.Name(record!)} is over: this server runs {pinned}.");
        }
    }

    /// <summary><c>--abandon</c>: with orvano stopped, removes the restore marker without restoring (AC-15).</summary>
    private static async Task AbandonAsync(Session session, CancellationToken cancellationToken)
    {
        var context = session.Context;
        var stack = session.Stack;
        var arguments = stack.RunArguments(["backup", "restore", "--abandon"], null, withDependencies: false);
        if (context.DryRun)
        {
            PrintPlan(context, session, null, [stack.StopOrvanoArguments, arguments],
                ["stop orvano, then remove the restore marker in a one off orvano container, restoring nothing", "leave orvano stopped"]);
            return;
        }

        using var held = Lock(session);
        await stack.StopOrvanoAsync(cancellationToken).ConfigureAwait(false);
        var outcome = await stack.RunBackupCommandAsync(arguments, stage => Progress(context, stage), cancellationToken).ConfigureAwait(false);
        var abandoned = Expect(session, outcome, ServerJsonContext.Default.BackupAbandoned, "The restore abandon command");
        var result = new ServerAbandonResult(abandoned.Abandoned);
        context.Output.Result(result, ServerJsonContext.Default.ServerAbandonResult, text =>
        {
            text.WriteLine(result.Abandoned ? "The restore marker is removed; nothing was restored." : "There was no restore marker to remove.");
            text.WriteLine($"Orvano is stopped. Start it with {session.Command("init")} (safe to run again), or restore a backup with {session.Command("restore")}.");
        });
    }

    internal static IDisposable Lock(Session session)
    {
        try
        {
            return session.Folder.Lock();
        }
        catch (CliException e) when (e.Code == "cli.server_busy")
        {
            throw BackupErrors.Busy(session.Folder.Dir);
        }
    }

    private static string? Printable(string? text) => text is null ? null : BackupLines.Printable(text);

    private static void PrintPlan(CliContext context, Session session, string? backupId, IReadOnlyList<IReadOnlyList<string>> commands, IReadOnlyList<string> steps)
    {
        var plan = new ServerBackupPlan(true, session.Folder.Dir, backupId, [.. commands.Select(c => $"docker {string.Join(' ', c)}")], steps);
        context.Output.Result(plan, ServerJsonContext.Default.ServerBackupPlan, text =>
        {
            text.WriteLine("Dry run: nothing was changed. The command would run:");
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

    /// <summary>A size in bytes as people read it: <c>812 B</c>, <c>4.2 MiB</c>, <c>1.3 GiB</c>.</summary>
    public static string Size(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = Math.Max(bytes, 0);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes.ToString(CultureInfo.InvariantCulture)} B" : $"{value.ToString("0.#", CultureInfo.InvariantCulture)} {units[unit]}";
    }
}
