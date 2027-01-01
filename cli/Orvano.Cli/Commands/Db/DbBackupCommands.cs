using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Functions;
using Orvano.Cli.Commands.Server;
using Orvano.Cli.Core;
using Orvano.Wire.Ids;

namespace Orvano.Cli.Commands.Db;

/// <summary>
/// <c>orvano db backup</c> and <c>orvano db restore</c> (spec 0092, AC-17): a backup of the project's rows over
/// <c>db_backup.create</c>, then <c>db_backup.get</c> until it ends; a restore of them over <c>db_backup.restore</c>, its
/// dry run shown and confirmed first, then <c>db_restore.get</c> until it ends. <c>orvano db backups list</c> is generated.
/// </summary>
internal static class DbBackupCommands
{
    /// <summary>How long to wait between two reads of a backup or restore that has not ended.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private const string DocsUrl = "https://orvano.dev/docs/operate/backups/";

    public static Command Backup(CliHost host)
    {
        var noWait = new Option<bool>("--no-wait") { Description = "Print the backup's ID once it is queued instead of waiting until it ends." };
        var command = new Command("backup", "Back up the rows of the project in use now (a project backup; the nightly instance backup holds them too).") { noWait };
        command.SetAction(Cli.Action(host, (context, parse, ct) => BackupAsync(context, parse.GetValue(noWait), ct)));
        return command;
    }

    public static Command Restore(CliHost host)
    {
        var backup = new Argument<string>("backup") { Description = "The backup to restore from (bkp_...), as orvano db backups list shows it." };
        var yes = new Option<bool>("--yes") { Description = "Restore without asking you to type the project's name." };
        var noWait = new Option<bool>("--no-wait") { Description = "Print the restore's ID once it is queued instead of waiting until it ends." };
        var command = new Command("restore", "Replace every row of the project's tables with a backup's. A backup of the current rows is taken first. Admins only.")
        {
            backup, yes, noWait,
        };
        command.SetAction(Cli.Action(host, (context, parse, ct) => RestoreAsync(context, parse.GetValue(backup)!, parse.GetValue(yes), parse.GetValue(noWait), ct)));
        return command;
    }

    // ---- orvano db backup ----------------------------------------------------------------------------------------

    private static async Task BackupAsync(CliContext context, bool noWait, CancellationToken cancellationToken)
    {
        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var options = DbCommands.InProject(project);
        await DbCommands.InProjectAsync(project, async () =>
        {
            if (context.DryRun)
            {
                var plan = await Disabled(() => api.DryRunAsync<object, DbBackupFields>(HttpMethod.Post, "/v1/db/backups", null, null,
                    DbBackupJsonContext.Default.DbBackupFields, options, cancellationToken)).ConfigureAwait(false);
                var dry = new JsonObject { ["dry_run"] = true, ["project"] = project.Id, ["kind"] = plan?.Kind ?? "project" };
                context.Output.Result(dry, output => output.WriteLine($"Dry run: the server would back up the rows of {Name(project)}. Nothing was started."));
                return;
            }

            var body = await Disabled(() => api.CallAsync<object, JsonElement>(HttpMethod.Post, "/v1/db/backups", null, null,
                DbBackupJsonContext.Default.JsonElement, options, cancellationToken)).ConfigureAwait(false);
            var backup = Read(body, DbBackupJsonContext.Default.DbBackupFields, api);
            var id = backup.Id ?? throw CliErrors.Unexpected($"The backup answer from {api.BaseUrl} names no backup.");
            if (!noWait)
            {
                context.Output.Notice($"Backing up the rows of {Name(project)} ({id}).");
                (body, backup) = await FollowAsync(context, backup.Status, () => api.GetAsync($"/v1/db/backups/{Uri.EscapeDataString(id)}",
                    DbBackupJsonContext.Default.JsonElement, cancellationToken, options), b => Read(b, DbBackupJsonContext.Default.DbBackupFields, api), b => b.Status,
                    $"Backup {id} keeps running on the server; see it with orvano db backups list.", cancellationToken).ConfigureAwait(false);
                if (backup.Status == "failed")
                {
                    throw BackupFailed(id, backup.FailureReason);
                }
            }

            context.Output.Result(Object(body), output =>
            {
                if (backup.Status == "succeeded")
                {
                    output.WriteLine($"Backed up the rows of {Name(project)}: {id}{(backup.TotalBytes is { } size ? $" ({ServerBackups.Size(size)})" : "")}.");
                    output.WriteLine($"Restore it with: orvano db restore {id}");
                }
                else
                {
                    output.WriteLine($"Backup {id} is {Printable(backup.Status)}. See it with: orvano db backups get {id}");
                }
            });
        }).ConfigureAwait(false);
    }

    // ---- orvano db restore ---------------------------------------------------------------------------------------

    private static async Task RestoreAsync(CliContext context, string backupId, bool yes, bool noWait, CancellationToken cancellationToken)
    {
        // An agent never restores rows (AC-11): refused before any call, as the server refuses it too.
        if (context.ResolveCredential(context.ResolveInstance()).IsAgent)
        {
            throw CliErrors.AgentTokenNotAllowed("db restore");
        }

        if (!BackupId.TryParse(backupId, null, out var parsed) || parsed.ToString() != backupId)
        {
            throw CliErrors.Usage($"{backupId} is not a backup ID.", "Pass an ID such as bkp_01jf...; list them with orvano db backups list.");
        }

        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var options = DbCommands.InProject(project);
        var path = $"/v1/db/backups/{backupId}/restore";
        await DbCommands.InProjectAsync(project, async () =>
        {
            // 1. The dry run: which tables lose their rows, with every check of the real request.
            var plan = await Disabled(() => api.DryRunAsync<object, DbRestoreFields>(HttpMethod.Post, path, null, null,
                DbBackupJsonContext.Default.DbRestoreFields, options, cancellationToken)).ConfigureAwait(false);
            var tables = plan?.ReplacedTables ?? [];
            var replaces = tables.Count == 0
                ? $"{Name(project)} has no tables, so the restore replaces no rows."
                : $"This replaces every row of: {string.Join(", ", tables.Select(Printable))}. A backup of the current rows is taken first.";
            if (context.DryRun)
            {
                var dry = new JsonObject
                {
                    ["dry_run"] = true,
                    ["project"] = project.Id,
                    ["backup_id"] = backupId,
                    ["replaced_tables"] = new JsonArray([.. tables.Select(t => (JsonNode?)JsonValue.Create(t))]),
                };
                context.Output.Result(dry, output =>
                {
                    output.WriteLine($"Dry run: the server would restore the rows of {Name(project)} from {backupId}. Nothing was changed.");
                    output.WriteLine(replaces);
                });
                return;
            }

            // 2. The confirmation: the project's name typed, or --yes; never a prompt without a terminal.
            context.Output.Notice(replaces);
            if (!yes)
            {
                var name = project.Name ?? project.Id;
                var command = $"orvano db restore {backupId} --yes";
                if (!context.Interactive)
                {
                    throw new CliException("cli.confirmation_required", $"Restoring {backupId} replaces the rows of {Name(project)}, so it needs your confirmation.",
                        $"Run {command}", ExitCodes.ConfirmationRequired);
                }

                var typed = context.Ask($"Type the project's name ({name}) to restore its rows from {backupId}: ")?.Trim();
                if (!string.Equals(typed, name, StringComparison.Ordinal))
                {
                    throw new CliException("cli.confirmation_required", $"The name typed does not match {name}, so nothing was restored.",
                        $"Run {command}", ExitCodes.ConfirmationRequired);
                }
            }

            // 3. The restore, then its progress until it ends.
            var body = await Disabled(() => api.CallAsync<object, JsonElement>(HttpMethod.Post, path, null, null, DbBackupJsonContext.Default.JsonElement, options,
                cancellationToken)).ConfigureAwait(false);
            var restore = Read(body, DbBackupJsonContext.Default.DbRestoreFields, api);
            var id = restore.Id ?? throw CliErrors.Unexpected($"The restore answer from {api.BaseUrl} names no restore.");
            if (!noWait)
            {
                context.Output.Notice($"Restoring the rows of {Name(project)} from {backupId} ({id}).");
                (body, restore) = await FollowAsync(context, restore.Status, () => api.GetAsync($"/v1/db/restores/{Uri.EscapeDataString(id)}",
                    DbBackupJsonContext.Default.JsonElement, cancellationToken, options), b => Read(b, DbBackupJsonContext.Default.DbRestoreFields, api), r => r.Status,
                    $"Restore {id} keeps running on the server; do not start it again. See it on the project's Database Backups page.", cancellationToken).ConfigureAwait(false);
                if (restore.Status == "failed")
                {
                    throw RestoreFailed(backupId, restore);
                }
            }

            context.Output.Result(Object(body), output =>
            {
                var safety = Id(restore.SafetyBackupId);
                if (restore.Status == "succeeded")
                {
                    output.WriteLine($"Restored {restore.Tables ?? 0} tables and {restore.Rows ?? 0} rows of {Name(project)} from {backupId}.");
                    output.WriteLine(safety is null
                        ? "  Safety backup: none"
                        : $"  Safety backup: {safety} (the rows as they were; go back with orvano db restore {safety})");
                }
                else
                {
                    output.WriteLine($"Restore {id} is {Printable(restore.Status)}. Its safety backup is taken first; list backups with orvano db backups list.");
                }
            });
        }).ConfigureAwait(false);
    }

    // ---- Shared --------------------------------------------------------------------------------------------------

    /// <summary>
    /// Reads again every <see cref="PollInterval"/> until the status is <c>succeeded</c> or <c>failed</c>, noting each new status.
    /// A read that still fails after the client's retries keeps its code and exit, with <paramref name="goesOn"/> as its hint, and so does a stop:
    /// the work runs on the server whether or not this command is still watching it.
    /// </summary>
    private static async Task<(JsonElement Body, T Fields)> FollowAsync<T>(CliContext context, string? status, Func<Task<JsonElement>> read, Func<JsonElement, T> fields,
        Func<T, string?> statusOf, string goesOn, CancellationToken cancellationToken)
    {
        var last = status;
        while (true)
        {
            JsonElement body;
            try
            {
                await context.Host.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
                body = await read().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw CliErrors.Interrupted(goesOn);
            }
            catch (CliException e)
            {
                throw new CliException(e.Code, e.Detail, e.Hint is null ? goesOn : $"{goesOn} {e.Hint}", e.ExitCode, e.Status, e.RequestId, e.DocsUrl, e.Title, e.Errors,
                    e.RetryAfter);
            }

            var current = fields(body);
            var now = statusOf(current);
            if (now is "succeeded" or "failed")
            {
                return (body, current);
            }

            if (now != last && now is not null)
            {
                context.Output.Notice($"  {(now == "running" ? "Running" : Printable(now))}");
                last = now;
            }
        }
    }

    /// <summary><c>backup.disabled</c> exits <c>9</c> (AC-17), not the <c>7</c> of its <c>409</c>; every other code keeps its exit.</summary>
    private static async Task<T> Disabled<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (CliException e) when (e.Code == "backup.disabled")
        {
            throw new CliException(e.Code, e.Detail, e.Hint ?? "Backups are off on this instance (ORVANO_BACKUPS_ENABLED=false). An admin of the server can turn them on.",
                ExitCodes.Unavailable, e.Status, e.RequestId, e.DocsUrl, e.Title, e.Errors, e.RetryAfter);
        }
    }

    private static T Read<T>(JsonElement body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, ApiClient api)
    {
        try
        {
            return body.ValueKind == JsonValueKind.Object && body.Deserialize(typeInfo) is { } value
                ? value
                : throw CliErrors.Unexpected($"The answer from {api.BaseUrl} is not the shape this CLI expects.");
        }
        catch (JsonException)
        {
            throw CliErrors.Unexpected($"The answer from {api.BaseUrl} is not the shape this CLI expects.");
        }
    }

    private static JsonObject Object(JsonElement body) => JsonObject.Create(body) ?? [];

    private static string Name(ProjectRef project) => project.Name ?? project.Id;

    private static string Printable(string? text) => BackupLines.Printable(text ?? "unknown");

    private static string? Id(string? text) => BackupLines.IsBackupId(text) ? text : null;

    private static CliException BackupFailed(string id, string? reason) =>
        new("cli.backup_failed", $"Backup {id} failed: {ReasonText(reason)}",
            reason == "target_unavailable" ? "The backup target cannot be reached; an admin of the server can check it in Instance settings, Backups."
            : "Try again with orvano db backup. If it fails again, an admin can read the server's logs.",
            ExitCodes.Failed, docsUrl: DocsUrl);

    private static CliException RestoreFailed(string backupId, DbRestoreFields restore)
    {
        var safety = Id(restore.SafetyBackupId);
        var unchanged = restore.FailureReason is not "interrupted" and not "timeout" and not "internal";
        return new("cli.restore_failed",
            $"The restore from {backupId} failed: {ReasonText(restore.FailureReason)}{(safety is null ? "" : $" Safety backup: {safety}.")}",
            restore.FailureReason switch
            {
                "schema_changed" => "The tables changed since that backup. Apply or revert migrations until they match it, or restore the instance.",
                "privileges" => "The database login may not set session_replication_role. Run GRANT SET ON PARAMETER session_replication_role TO <the owner login>, then try again.",
                _ when unchanged => "The rows are as they were before the restore. Fix the cause, then run orvano db restore again.",
                _ => safety is null ? "Check the rows, then run orvano db restore again." : $"Check the rows; go back to how they were with orvano db restore {safety}.",
            },
            ExitCodes.Failed, docsUrl: DocsUrl);
    }

    private static string ReasonText(string? reason) => reason switch
    {
        "schema_changed" => "the project's tables changed since the backup.",
        "privileges" => "the database login may not load rows with checks off.",
        "safety_backup_failed" => "the backup of the current rows failed, so nothing was changed.",
        "download_failed" => "the backup could not be read from its target.",
        "key_missing" => "the master key that encrypted the backup is not configured.",
        "load_failed" => "the backup's rows did not load into the current tables (a constraint added since?); everything was rolled back.",
        "timeout" => "it ran past the server's time limit.",
        "interrupted" => "the server stopped while it ran.",
        "target_unavailable" => "the backup target could not be reached.",
        "target_unwritable" => "the backup target could not be written.",
        "out_of_space" => "the server ran out of disk space.",
        "dump_failed" => "the database dump failed.",
        "fence_busy" => "other work held the project too long.",
        null or "" => "no reason given.",
        _ => $"{Printable(reason)}.",
    };
}
