using System.CommandLine;
using System.Text.RegularExpressions;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Db;

/// <summary>
/// <c>orvano db migrate up [--confirm &lt;name&gt;]... [--yes]</c> (spec 0031, AC-17): checks every pending file, then
/// plans and applies them one by one in name order, stopping at the first failure.
/// </summary>
internal static partial class MigrateUpCommand
{
    /// <summary>The precheck plan's description. A dry run writes nothing, so it never shows up anywhere.</summary>
    public const string CheckDescription = "orvano db migrate up check";

    private static readonly Option<string[]> Confirm = new("--confirm")
    {
        Description = "Confirm a drop by its name (a table, or table.column). Repeat it for each name the plan lists.",
        AllowMultipleArgumentsPerToken = false,
    };

    private static readonly Option<bool> Yes = new("--yes") { Description = "Apply without asking first." };

    /// <summary>Spec 0061, AC-20: why, sent on every apply; a person reads it when an agent's apply waits for approval.</summary>
    private static readonly Option<string> Reason = new("--reason")
    {
        Description = "Why you make this change (at most 500 characters). When an agent token's apply waits for a person's approval, they read it.",
    };

    /// <summary>The server's limit on <c>reason</c> (spec 0061, AC-2).</summary>
    public const int MaxReasonLength = 500;

    [GeneratedRegex(@"^operations\[(\d+)\]\.?(.*)$")]
    private static partial Regex OperationField();

    public static Command Create(CliHost host)
    {
        var command = new Command("up", "Apply every pending migration file to the project, in name order.") { Confirm, Yes, Reason };
        command.SetAction(Cli.Action(host, RunAsync));
        return command;
    }

    private static async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        _ = CheckReason(parse.GetValue(Reason));
        var files = MigrationFiles.Read(context.Root.MigrationsFolder);
        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        using var api = context.Api(instance, credential);
        var project = await context.ResolveProjectAsync(api, instance, cancellationToken, credential).ConfigureAwait(false);
        await DbCommands.InProjectAsync(project, () => UpAsync(context, parse, api, project, files, cancellationToken)).ConfigureAwait(false);
    }

    private static async Task UpAsync(CliContext context, ParseResult parse, ApiClient api, ProjectRef project, IReadOnlyList<MigrationFile> files, CancellationToken cancellationToken)
    {
        var applied = await DbCommands.ListAppliedAsync(api, project, cancellationToken).ConfigureAwait(false);
        var pending = MigrationFiles.Match(files, applied).Files.Where(f => f.Applied is null).ToList();
        if (pending.FirstOrDefault(f => f.File.Operations.Count == 0) is { } empty)
        {
            throw CliErrors.MigrationFileInvalid(empty.File.File, "it has no operations. Add operations or delete the file.");
        }

        if (pending.Count == 0)
        {
            var version = await DbCommands.SchemaVersionAsync(api, project, cancellationToken).ConfigureAwait(false);
            if (context.DryRun)
            {
                PrintCheck(context, new MigrateUpCheckResult(true, project, [], [], [], []));
            }
            else
            {
                PrintApplied(context, new MigrateUpResult(project, [], version));
            }

            return;
        }

        // The check: one dry run plan of every pending operation in order, when they fit in one plan.
        var check = await CheckAsync(api, project, pending, cancellationToken).ConfigureAwait(false);
        var needed = check.Confirm
            .Concat(pending.SelectMany(f => MigrationFiles.LocalConfirm(f.File.Operations)))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        if (context.DryRun)
        {
            PrintCheck(context, check with { Confirm = needed });
            return;
        }

        var confirmed = (parse.GetValue(Confirm) ?? []).ToHashSet(StringComparer.Ordinal);
        AskForMissing(context, needed, confirmed);

        if (context.Interactive && !parse.GetValue(Yes))
        {
            Summarize(context, check);
            var answer = context.Ask("Apply these migrations? [y/N] ")?.Trim();
            if (!string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) && !string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
            {
                throw CliErrors.Interrupted().As("cli.interrupted", "Stopped: nothing was applied.", null, ExitCodes.Interrupted);
            }
        }

        var reason = CheckReason(parse.GetValue(Reason));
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
                var (ran, waits) = await ApplyAsync(context, api, project, file, confirmed, reason, cancellationToken).ConfigureAwait(false);
                if (waits is not null)
                {
                    // Spec 0061, AC-20: the plan stays planned for a person; nothing after it may run first.
                    context.Output.Notice($"pending_approval: {waits.PendingApproval.Id}");
                    context.Output.Notice("A person must approve this in the console (AI, Approvals). Files after it were not applied.");
                    throw CliErrors.ApprovalPending([.. done], waits);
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

        var schemaVersion = await DbCommands.SchemaVersionAsync(api, project, cancellationToken).ConfigureAwait(false);
        PrintApplied(context, new MigrateUpResult(project, done, schemaVersion));
    }

    private static async Task<MigrateUpCheckResult> CheckAsync(ApiClient api, ProjectRef project, IReadOnlyList<FileState> pending, CancellationToken cancellationToken)
    {
        var listed = pending.Select(f => new PendingFile(f.File.File, f.File.Operations.Count)).ToList();
        var operations = pending.SelectMany(f => f.File.Operations).ToList();
        if (operations.Count > MigrationFiles.MaxOperations)
        {
            // Too many for one plan: each file is checked when it is planned. The local count still runs.
            return new MigrateUpCheckResult(true, project, listed, [], [], []);
        }

        var starts = Starts(pending);
        MigrationBody? plan;
        try
        {
            // No Idempotency-Key: a dry run writes nothing, and a key could replay an older answer.
            plan = await api.DryRunAsync(HttpMethod.Post, "/v1/db/migrations", new PlanMigrationRequest(CheckDescription, operations),
                CliJsonContext.Default.PlanMigrationRequest, CliJsonContext.Default.MigrationBody,
                new CallOptions { Project = project.Id, Idempotent = false }, cancellationToken).ConfigureAwait(false);
        }
        catch (CliException e) when (e.Errors.Count > 0)
        {
            throw e.WithErrors([.. e.Errors.Select(error => MapField(error, starts))]);
        }

        if (plan is null)
        {
            throw CliErrors.Unexpected("The check answered no plan.");
        }

        var warnings = plan.Warnings.Select(w =>
        {
            var (file, index) = Locate(w.Operation, starts);
            return new FileWarning(file, index, w.Kind, w.Target, w.Message);
        }).ToList();
        return new MigrateUpCheckResult(true, project, listed, plan.Sql, warnings, plan.Confirm);
    }

    /// <summary>A blank reason is none; a longer one than the server takes is refused before anything is sent.</summary>
    internal static string? CheckReason(string? reason)
    {
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        return trimmed.Length > MaxReasonLength
            ? throw CliErrors.Usage($"--reason holds {trimmed.Length} characters; at most {MaxReasonLength} are allowed.", "Shorten the reason.")
            : trimmed;
    }

    private static async Task<(AppliedFile? Applied, PendingFileApproval? Waits)> ApplyAsync(
        CliContext context, ApiClient api, ProjectRef project, FileState file, HashSet<string> confirmed, string? reason, CancellationToken cancellationToken)
    {
        var starts = new List<(string File, int Start, int Count)> { (file.File.File, 0, file.File.Operations.Count) };
        MigrationBody plan;
        try
        {
            plan = await api.PostAsync("/v1/db/migrations", new PlanMigrationRequest(file.File.Stem, file.File.Operations),
                CliJsonContext.Default.PlanMigrationRequest, CliJsonContext.Default.MigrationBody,
                new CallOptions { Project = project.Id }, cancellationToken).ConfigureAwait(false);
        }
        catch (CliException e) when (e.Errors.Count > 0)
        {
            throw e.WithErrors([.. e.Errors.Select(error => MapField(error, starts))]);
        }

        MigrationBody result;
        try
        {
            // A rename across files can make this plan ask for a name the check did not.
            var missing = plan.Confirm.Where(n => !confirmed.Contains(n)).ToList();
            if (missing.Count > 0)
            {
                throw CliErrors.ConfirmationRequired(missing, RerunCommand(context, [.. confirmed, .. missing]));
            }

            result = await api.PostAsync($"/v1/db/migrations/{Uri.EscapeDataString(plan.Id)}/apply", new ApplyMigrationRequest(plan.Confirm, reason),
                CliJsonContext.Default.ApplyMigrationRequest, CliJsonContext.Default.MigrationBody,
                new CallOptions { Project = project.Id, Timeout = ApiClient.ApplyTimeout }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            var discarded = await DiscardAsync(api, project, plan.Id).ConfigureAwait(false);
            if (e is CliException { Code: "db.migration_failed" })
            {
                // The server's hint offers to apply the same plan again; the CLI plans each file afresh instead.
                context.Output.Notice(discarded
                    ? $"Discarded the plan for {file.File.File}. Fix what the error names, then run orvano db migrate up again."
                    : $"Could not discard the plan {plan.Id} for {file.File.File}; it expires on its own. Fix what the error names, then run orvano db migrate up again.");
            }

            throw;
        }

        // Spec 0061: an agent's apply that waits for a person keeps its plan; discarding it would void the approval.
        return result.PendingApproval is { } waits
            ? (null, new PendingFileApproval(file.File.File, result.Id, waits))
            : (new AppliedFile(file.File.File, result.Id, result.Version, plan.Warnings, file.OutOfOrder), null);
    }

    // Best effort: a plan that is not discarded expires on its own (spec 0028).
    private static async Task<bool> DiscardAsync(ApiClient api, ProjectRef project, string id)
    {
        try
        {
            await api.DeleteAsync($"/v1/db/migrations/{Uri.EscapeDataString(id)}", new CallOptions { Project = project.Id, Retry = false }, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (CliException)
        {
            return false;
        }
        catch (NotSentException)
        {
            return false;
        }
    }

    private static void AskForMissing(CliContext context, IReadOnlyList<string> needed, HashSet<string> confirmed)
    {
        var missing = needed.Where(n => !confirmed.Contains(n)).ToList();
        if (missing.Count == 0)
        {
            return;
        }

        if (context.Interactive)
        {
            var typed = context.Ask(
                $"These migrations drop data: {string.Join(", ", missing)}.\nType each name to confirm, separated by spaces, or press Enter to stop: ");
            foreach (var name in (typed ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                confirmed.Add(name);
            }

            missing = [.. missing.Where(n => !confirmed.Contains(n))];
            if (missing.Count == 0)
            {
                return;
            }
        }

        throw CliErrors.ConfirmationRequired(missing, RerunCommand(context, [.. confirmed.Where(needed.Contains), .. missing]));
    }

    /// <summary>The exact command that confirms every name, with the flags that chose the instance and project.</summary>
    internal static string RerunCommand(CliContext context, IEnumerable<string> names)
    {
        var parts = new List<string> { "orvano db migrate up" };
        if (context.UrlFlag is { Length: > 0 } url)
        {
            parts.Add($"--url {Quote(url)}");
        }

        if (context.ProjectFlag is { Length: > 0 } project)
        {
            parts.Add($"--project {Quote(project)}");
        }

        parts.AddRange(names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(n => $"--confirm {n}"));
        return string.Join(' ', parts);
    }

    private static string Quote(string value) => value.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or '$' or '`' or '\\')
        ? $"'{value.Replace("'", "'\\''", StringComparison.Ordinal)}'"
        : value;

    private static List<(string File, int Start, int Count)> Starts(IReadOnlyList<FileState> pending)
    {
        var starts = new List<(string File, int Start, int Count)>();
        var start = 0;
        foreach (var file in pending)
        {
            starts.Add((file.File.File, start, file.File.Operations.Count));
            start += file.File.Operations.Count;
        }

        return starts;
    }

    private static (string File, int Index) Locate(int operation, List<(string File, int Start, int Count)> starts)
    {
        foreach (var (file, start, count) in starts)
        {
            if (operation >= start && operation < start + count)
            {
                return (file, operation - start);
            }
        }

        return (starts[^1].File, operation);
    }

    /// <summary>Maps <c>operations[n].column</c> to <c>&lt;file&gt;, operation &lt;n - start&gt;, column</c>.</summary>
    internal static CliFieldError MapField(CliFieldError error, List<(string File, int Start, int Count)> starts)
    {
        var match = OperationField().Match(error.Field);
        if (!match.Success || !int.TryParse(match.Groups[1].ValueSpan, out var index))
        {
            return error;
        }

        var (file, local) = Locate(index, starts);
        var rest = match.Groups[2].Value;
        return error with { Field = rest.Length == 0 ? $"{file}, operation {local}" : $"{file}, operation {local}, {rest}" };
    }

    private static void Summarize(CliContext context, MigrateUpCheckResult check)
    {
        var lines = new List<string> { $"Ready to apply {check.Pending.Count} migration file{(check.Pending.Count == 1 ? "" : "s")} to {check.Project.Name ?? check.Project.Id}:" };
        lines.AddRange(check.Pending.Select(p => $"  {p.File} ({p.Operations} operation{(p.Operations == 1 ? "" : "s")})"));
        if (check.Sql.Count > 0)
        {
            lines.Add($"{check.Sql.Count} SQL statement{(check.Sql.Count == 1 ? "" : "s")}. Run with --dry-run to see them.");
        }

        lines.AddRange(check.Warnings.Select(w => $"  Warning: {w.File}, operation {w.Operation}: {w.Message}"));
        context.Output.Prompt(string.Join('\n', lines) + "\n");
    }

    private static void PrintCheck(CliContext context, MigrateUpCheckResult check) =>
        context.Output.Result(check, CliJsonContext.Default.MigrateUpCheckResult, text =>
        {
            if (check.Pending.Count == 0)
            {
                text.WriteLine("Dry run: nothing to apply. Every migration file is applied.");
                return;
            }

            text.WriteLine($"Dry run: {check.Pending.Count} pending file{(check.Pending.Count == 1 ? "" : "s")} for {check.Project.Name ?? check.Project.Id}. Nothing was applied.");
            foreach (var file in check.Pending)
            {
                text.WriteLine($"  {file.File} ({file.Operations} operation{(file.Operations == 1 ? "" : "s")})");
            }

            if (check.Sql.Count > 0)
            {
                text.WriteLine("SQL:");
                foreach (var statement in check.Sql)
                {
                    text.WriteLine($"  {statement};");
                }
            }
            else
            {
                text.WriteLine($"The pending files hold more than {MigrationFiles.MaxOperations} operations together, so each is checked when it is planned.");
            }

            foreach (var warning in check.Warnings)
            {
                text.WriteLine($"Warning: {warning.File}, operation {warning.Operation}: {warning.Message}");
            }

            if (check.Confirm.Count > 0)
            {
                text.WriteLine($"Needs confirmation: {string.Join(", ", check.Confirm)}. Pass --confirm <name> for each.");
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
        });
}
