using System.CommandLine;
using System.Text.Json;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Db;

/// <summary>
/// <c>orvano db migrate up [--confirm &lt;name&gt;]... [--yes]</c> (spec 0031, AC-17): checks every pending file, then
/// plans and applies them one by one in name order, stopping at the first failure.
/// </summary>
internal static class MigrateUpCommand
{
    private static readonly Option<string[]> Confirm = new("--confirm")
    {
        Description = "Confirm a drop by its name (a table, or table.column). Repeat it for each name the plan lists.",
        AllowMultipleArgumentsPerToken = false,
    };

    private static readonly Option<bool> Yes = new("--yes") { Description = "Apply without asking first. Needed when the CLI cannot ask, as in a script or a coding agent." };

    /// <summary>Spec 0061, AC-20: why, sent on every apply; a person reads it when an agent's apply waits for approval.</summary>
    private static readonly Option<string> Reason = new("--reason")
    {
        Description = "Why you make this change (at most 500 characters). When an agent token's apply waits for a person's approval, they read it.",
    };

    public static Command Create(CliHost host)
    {
        var command = new Command("up", "Apply every pending migration file to the project, in name order.") { Confirm, Yes, Reason, DbCommands.Database };
        command.SetAction(Cli.Action(host, RunAsync));
        return command;
    }

    private static async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        _ = MigrationRunner.CheckReason(parse.GetValue(Reason));
        var database = DbCommands.DatabaseOf(parse);
        var files = MigrationFiles.Read(DbCommands.FolderOf(context.Root, database));
        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        using var api = context.Api(instance, credential);
        var project = await context.ResolveProjectAsync(api, instance, cancellationToken, credential).ConfigureAwait(false);
        await DbCommands.InProjectAsync(project, () => UpAsync(context, parse, api, project, database, files, cancellationToken)).ConfigureAwait(false);
    }

    private static async Task UpAsync(CliContext context, ParseResult parse, ApiClient api, ProjectRef project, string database, IReadOnlyList<MigrationFile> files, CancellationToken cancellationToken)
    {
        var applied = await DbCommands.ListAppliedAsync(api, project, database, cancellationToken).ConfigureAwait(false);
        var pending = MigrationFiles.Match(files, applied).Files.Where(f => f.Applied is null).ToList();
        if (pending.FirstOrDefault(f => f.File.Operations.Count == 0) is { } empty)
        {
            throw CliErrors.MigrationFileInvalid(empty.File.File, "it has no operations. Add operations or delete the file.");
        }

        if (pending.Count == 0)
        {
            var version = await DbCommands.SchemaVersionAsync(api, project, database, cancellationToken).ConfigureAwait(false);
            if (context.DryRun)
            {
                PrintCheck(context, new MigrateUpCheckResult(true, project, database, [], [], [], [], []));
            }
            else
            {
                PrintApplied(context, new MigrateUpResult(project, [], version, []));
            }

            return;
        }

        // The check: one dry run plan of every pending operation in order, when they fit in one plan.
        var check = await MigrationRunner.CheckAsync(api, project, database, pending, cancellationToken).ConfigureAwait(false);
        var needed = check.Confirm
            .Concat(pending.SelectMany(f => MigrationFiles.LocalConfirm(f.File.Operations)))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        check = check with { Confirm = needed };

        if (context.DryRun)
        {
            PrintCheck(context, check);
            return;
        }

        // Spec 0104, AC-2 and AC-4: what will change comes before every question, and before every run.
        var yes = parse.GetValue(Yes);
        var reason = MigrationRunner.CheckReason(parse.GetValue(Reason));
        var confirmed = (parse.GetValue(Confirm) ?? []).ToHashSet(StringComparer.Ordinal);
        PrintPlan(context, check, asks: context.Interactive && (!yes || needed.Any(n => !confirmed.Contains(n))));
        var rerun = new Rerun(context, "orvano db migrate up",
        [
            .. parse.GetResult(DbCommands.Database) is { Implicit: false } ? [("--database", database)] : Array.Empty<(string, string?)>(),
            .. reason is null ? Array.Empty<(string, string?)>() : [("--reason", reason)],
            .. yes || !context.Interactive ? [("--yes", null)] : Array.Empty<(string, string?)>(),
        ]);
        var missing = MigrationRunner.AskForMissing(context, "These migrations drop data", needed, confirmed);
        if (missing.Count > 0 || (!yes && !context.Interactive))
        {
            throw CliErrors.ConfirmationRequired(
                missing.Count > 0
                    ? MigrationChanges.NeedsNames(missing)
                    : $"Nothing was applied: the CLI cannot ask here, so applying {Count(check.Pending.Count, "migration file")} to {check.Project.Name ?? check.Project.Id} needs --yes.",
                rerun.With(needed),
                JsonSerializer.SerializeToNode(check with { DryRun = false }, CliJsonContext.Default.MigrateUpCheckResult));
        }

        if (!yes && !MigrationRunner.AskYes(context, "Apply these migrations? [y/N] "))
        {
            throw CliErrors.Interrupted().As("cli.interrupted", "Stopped: nothing was applied.", null, ExitCodes.Interrupted);
        }

        var done = new List<AppliedFile>();
        foreach (var file in pending)
        {
            if (file.OutOfOrder)
            {
                context.Output.Notice($"Warning: {file.File.File} sorts before a migration the project already applied. Applying it anyway.");
            }

            // Progress on stderr before each file; the summary on stdout says what was applied.
            context.Output.Notice($"Applying {file.File.File}...");
            try
            {
                var (ran, waits) = await MigrationRunner.ApplyAsync(context, api, project, database, file, confirmed, reason, rerun, cancellationToken).ConfigureAwait(false);
                if (waits is not null)
                {
                    // Spec 0061, AC-20: the plan stays planned for a person; nothing after it may run first.
                    context.Output.Notice($"pending_approval: {waits.PendingApproval.Id}");
                    context.Output.Notice("A person must approve this in the console (AI, Approvals). Files after it were not applied.");
                    throw CliErrors.ApprovalPending([.. done], waits, rerun.Command);
                }

                done.Add(ran!);
            }
            catch (CliException error) when (done.Count > 0)
            {
                var before = error.Approval is null ? "Applied before this failure" : "Applied before it";
                context.Output.Notice($"{before}, and still applied: {string.Join(", ", done.Select(d => d.File))}.");
                throw;
            }
        }

        var schemaVersion = await DbCommands.SchemaVersionAsync(api, project, database, cancellationToken).ConfigureAwait(false);
        PrintApplied(context, new MigrateUpResult(project, done, schemaVersion, MigrationChanges.ClosedTables(pending.SelectMany(f => f.File.Operations))));
    }

    private static string Count(int count, string what) => $"{count} {what}{(count == 1 ? "" : "s")}";

    // On stderr. With --json only when a question follows, since the person who answers needs to read it.
    private static void PrintPlan(CliContext context, MigrateUpCheckResult check, bool asks)
    {
        void Write(string line)
        {
            if (asks)
            {
                context.Output.Prompt(line + "\n");
            }
            else
            {
                context.Output.Notice(line);
            }
        }

        Write($"Ready to apply {Count(check.Pending.Count, "migration file")} to {check.Project.Name ?? check.Project.Id}, database {check.Database}:");
        foreach (var line in PlanLines(check))
        {
            Write(line);
        }

        if (check.Sql.Count > 0)
        {
            Write($"Run with --dry-run to see the {Count(check.Sql.Count, "SQL statement")}.");
        }
    }

    // The files with their changes, the server's warnings, the tables nobody can see and the names that delete data.
    private static IEnumerable<string> PlanLines(MigrateUpCheckResult check)
    {
        foreach (var file in check.Pending)
        {
            yield return $"  {file.File}";
            foreach (var change in file.Changes)
            {
                yield return $"    {change.Sign} {change.Text}";
            }
        }

        foreach (var warning in check.Warnings)
        {
            yield return $"Warning: {warning.File}, operation {warning.Operation}: {MigrationChanges.Clean(warning.Message)}";
        }

        if (MigrationChanges.ClosedText(check.ClosedTables) is { } closed)
        {
            yield return $"Note: {closed}";
        }

        if (check.Confirm.Count > 0)
        {
            yield return $"Deletes data: {string.Join(", ", check.Confirm.Select(MigrationChanges.Printable))}. Confirm each with --confirm <name>.";
        }
    }

    private static void PrintCheck(CliContext context, MigrateUpCheckResult check) =>
        context.Output.Result(check, CliJsonContext.Default.MigrateUpCheckResult, text =>
        {
            if (check.Pending.Count == 0)
            {
                text.WriteLine("Dry run: nothing to apply. Every migration file is applied.");
                return;
            }

            text.WriteLine($"Dry run: {Count(check.Pending.Count, "pending file")} for {check.Project.Name ?? check.Project.Id}, database {check.Database}. Nothing was applied.");
            foreach (var line in PlanLines(check))
            {
                text.WriteLine(line);
            }

            if (check.Sql.Count > 0)
            {
                text.WriteLine("SQL:");
                foreach (var statement in check.Sql)
                {
                    text.WriteLine($"  {MigrationChanges.Clean(statement)};");
                }
            }
            else if (check.Checked)
            {
                text.WriteLine("SQL: none, since these changes need no statement.");
            }
            else
            {
                text.WriteLine($"The pending files hold more than {MigrationFiles.MaxOperations} operations together, so each is checked when it is planned.");
            }

            if (!context.Interactive)
            {
                text.WriteLine("A real run needs --yes here, since the CLI cannot ask.");
            }
        });

    private static void PrintApplied(CliContext context, MigrateUpResult result) =>
        context.Output.Result(result, CliJsonContext.Default.MigrateUpResult, text =>
        {
            if (result.Applied.Count == 0)
            {
                text.WriteLine($"Nothing to apply: every migration file is applied. Schema version {result.SchemaVersion}.");
                return;
            }

            foreach (var file in result.Applied)
            {
                text.WriteLine($"Applied {file.File} as {file.MigrationId}, version {file.Version}{(file.OutOfOrder ? " (out of order)" : "")}.");
                foreach (var warning in file.Warnings)
                {
                    text.WriteLine($"  Warning: operation {warning.Operation}: {warning.Message}");
                }
            }

            text.WriteLine($"Schema version {result.SchemaVersion}.");
            if (MigrationChanges.ClosedText(result.ClosedTables) is { } closed)
            {
                text.WriteLine($"Note: {closed}");
            }
        });
}
