using System.Text.RegularExpressions;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Db;

/// <summary>
/// Runs pending migration files (spec 0031, AC-17), shared by <c>orvano db migrate up</c> and <c>orvano apply</c>
/// (spec 0075, AC-15): the check, one file's plan and apply, the confirmations and the rerun command.
/// </summary>
internal static partial class MigrationRunner
{
    /// <summary>The precheck plan's description. A dry run writes nothing, so it never shows up anywhere.</summary>
    public const string CheckDescription = "orvano db migrate up check";

    /// <summary>The server's limit on <c>reason</c> (spec 0061, AC-2).</summary>
    public const int MaxReasonLength = 500;

    [GeneratedRegex(@"^operations\[(\d+)\]\.?(.*)\z")]
    private static partial Regex OperationField();

    internal static async Task<MigrateUpCheckResult> CheckAsync(ApiClient api, ProjectRef project, string database, IReadOnlyList<FileState> pending, CancellationToken cancellationToken)
    {
        var operations = pending.SelectMany(f => f.File.Operations).ToList();
        var closed = MigrationChanges.ClosedTables(operations);
        if (operations.Count > MigrationFiles.MaxOperations)
        {
            // Too many for one plan: each file is checked when it is planned. The local count still runs.
            return new MigrateUpCheckResult(true, project, database, MigrationChanges.Files(pending, null), [], [], [], closed);
        }

        var starts = Starts(pending);
        MigrationBody? plan;
        try
        {
            // No Idempotency-Key: a dry run writes nothing, and a key could replay an older answer.
            plan = await api.DryRunAsync(HttpMethod.Post, DbCommands.Base(database) + "/migrations", new PlanMigrationRequest(CheckDescription, operations),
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
        return new MigrateUpCheckResult(true, project, database, MigrationChanges.Files(pending, plan.Operations), plan.Sql, warnings, plan.Confirm, closed) { Checked = true };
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

    internal static async Task<(AppliedFile? Applied, PendingFileApproval? Waits)> ApplyAsync(
        CliContext context, ApiClient api, ProjectRef project, string database, FileState file, HashSet<string> confirmed, string? reason, Rerun rerun, CancellationToken cancellationToken)
    {
        var starts = new List<(string File, int Start, int Count)> { (file.File.File, 0, file.File.Operations.Count) };
        MigrationBody plan;
        try
        {
            plan = await api.PostAsync(DbCommands.Base(database) + "/migrations", new PlanMigrationRequest(file.File.Description, file.File.Operations),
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
                throw CliErrors.ConfirmationRequired(MigrationChanges.NeedsNames(missing), rerun.With([.. confirmed, .. missing]));
            }

            result = await api.PostAsync($"{DbCommands.Base(database)}/migrations/{Uri.EscapeDataString(plan.Id)}/apply", new ApplyMigrationRequest(plan.Confirm, reason),
                CliJsonContext.Default.ApplyMigrationRequest, CliJsonContext.Default.MigrationBody,
                new CallOptions { Project = project.Id, Timeout = ApiClient.ApplyTimeout }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            var discarded = await DiscardAsync(api, project, database, plan.Id).ConfigureAwait(false);
            if (e is CliException { Code: "db.migration_failed" })
            {
                // The server's hint offers to apply the same plan again; the CLI plans each file afresh instead.
                context.Output.Notice(discarded
                    ? $"Discarded the plan for {file.File.File}. Fix what the error names, then run {rerun.Command} again."
                    : $"Could not discard the plan {plan.Id} for {file.File.File}; it expires on its own. Fix what the error names, then run {rerun.Command} again.");
            }

            throw;
        }

        // Spec 0061: an agent's apply that waits for a person keeps its plan; discarding it would void the approval.
        return result.PendingApproval is { } waits
            ? (null, new PendingFileApproval(file.File.File, result.Id, waits))
            : (new AppliedFile(file.File.File, result.Id, result.Version, plan.Warnings, file.OutOfOrder), null);
    }

    // Best effort: a plan that is not discarded expires on its own (spec 0028).
    internal static async Task<bool> DiscardAsync(ApiClient api, ProjectRef project, string database, string id)
    {
        try
        {
            await api.DeleteAsync($"{DbCommands.Base(database)}/migrations/{Uri.EscapeDataString(id)}", new CallOptions { Project = project.Id, Retry = false }, CancellationToken.None).ConfigureAwait(false);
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

    /// <summary>
    /// The names of <paramref name="needed"/> that nobody confirmed. In a terminal it asks for them first, and the names
    /// typed join <paramref name="confirmed"/>.
    /// </summary>
    internal static IReadOnlyList<string> AskForMissing(CliContext context, string what, IReadOnlyList<string> needed, HashSet<string> confirmed)
    {
        var missing = needed.Where(n => !confirmed.Contains(n)).ToList();
        if (missing.Count == 0 || !context.Interactive)
        {
            return missing;
        }

        var typed = context.Ask($"{what}: {string.Join(", ", missing.Select(MigrationChanges.Printable))}.\nType each name to confirm, separated by spaces, or press Enter to stop: ");
        foreach (var name in (typed ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            confirmed.Add(name);
        }

        return [.. missing.Where(n => !confirmed.Contains(n))];
    }

    /// <summary>Whether the person answered yes.</summary>
    internal static bool AskYes(CliContext context, string question)
    {
        var answer = context.Ask(question)?.Trim();
        return string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) || string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);
    }

    internal static List<(string File, int Start, int Count)> Starts(IReadOnlyList<FileState> pending)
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

}
