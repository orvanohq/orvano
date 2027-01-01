using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Commands.Functions;
using Orvano.Cli.Core;
using Orvano.Cli.Core.Operations;
using Orvano.Wire.Config;

namespace Orvano.Cli.Commands.Config;

/// <summary>
/// <c>orvano apply</c> (spec 0075, AC-13 to AC-22): works out the plan, confirms it, then makes each change in
/// *Order*, the migration files at their step, stopping at the first failure.
/// </summary>
internal static class ApplyCommand
{
    private static readonly Option<bool> Yes = new("--yes") { Description = "Apply without asking first. Needed when the CLI cannot ask, as in a script or a coding agent." };

    private static readonly Option<string[]> Confirm = new("--confirm")
    {
        Description = "Confirm a destructive change by its name (a table, table.column, bucket:<name>, function:<name>, topic:<key>, oauth:<provider>, database:<name>). Repeat it for each.",
        AllowMultipleArgumentsPerToken = false,
    };

    private static readonly Option<string?> Reason = new("--reason")
    {
        Description = "Why you make this change (at most 500 characters). A person reads it when an agent's change waits for approval.",
    };

    private static readonly Option<string?> PlanFile = new("--plan") { Description = "Apply only if the plan is still the one orvano plan --out wrote to this file." };

    public const string Command = "orvano apply";

    public static Command Create(CliHost host)
    {
        var command = new Command("apply", "Make the linked project match orvano.json and your migration files.")
        {
            Yes, Confirm, Reason, PlanCommand.SetSecrets, PlanCommand.Deploy, PlanFile,
        };
        command.SetAction(Cli.Action(host, RunAsync));
        return command;
    }

    private static async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var reason = MigrationRunner.CheckReason(parse.GetValue(Reason));
        JsonObject? saved = null;
        if (parse.GetValue(PlanFile) is { } planPath)
        {
            saved = ReadSaved(Path.GetFullPath(planPath, context.Host.WorkingDirectory));
        }

        using var plan = await ConfigPlanner.BuildAsync(context, new ConfigPlanner.Options(parse.GetValue(PlanCommand.SetSecrets), parse.GetValue(PlanCommand.Deploy)),
            cancellationToken).ConfigureAwait(false);

        if (ConfigPlanner.RefusalError(plan) is { } refused)
        {
            PrintPlan(context, plan, asks: false);
            throw refused;
        }

        if (plan.DatabaseManaged && plan.NotInFiles.Count > 0)
        {
            throw CliErrors.MigrationsNotInFiles([.. plan.NotInFiles.Select(n => $"{n.Migration.Id}{n.Database.Of} ({n.Migration.Description ?? "no description"})")]);
        }

        if (saved is not null)
        {
            if (saved["project"]?["id"]?.GetValue<string>() != plan.Project.Id)
            {
                throw CliErrors.PlanStale($"The saved plan is for the project {saved["project"]?["id"]}, not {plan.Project.Id}.");
            }

            if (saved["digest"]?.GetValue<string>() != plan.Digest)
            {
                throw CliErrors.PlanStale("The project or your files changed since this plan was saved.");
            }
        }

        if (context.DryRun)
        {
            // AC-22: every change checked, nothing asked, nothing changed.
            var document = plan.ToDocument(dryRun: true);
            document["confirm"] = new JsonArray([.. plan.ConfirmNames.Select(n => (JsonNode)n)]);
            context.Output.Result(document, output =>
            {
                foreach (var line in plan.TextLines())
                {
                    output.WriteLine(line);
                }

                if (plan.ConfirmNames.Count > 0)
                {
                    output.WriteLine($"A real run needs these confirmed: {string.Join(", ", plan.ConfirmNames.Select(MigrationChanges.Printable))}.");
                }

                output.WriteLine("Dry run: nothing was changed.");
                if (!context.Interactive && plan.NeedsYes)
                {
                    output.WriteLine("A real run needs --yes here, since the CLI cannot ask.");
                }
            });
            return;
        }

        if (!plan.HasWork)
        {
            Finish(context, plan, new Outcome());
            return;
        }

        var yes = parse.GetValue(Yes);
        var rerun = RerunOf(context, parse, reason, midRun: false);
        var confirmed = (parse.GetValue(Confirm) ?? []).ToHashSet(StringComparer.Ordinal);
        PrintPlan(context, plan, asks: context.Interactive && (!yes || plan.ConfirmNames.Any(n => !confirmed.Contains(n))));
        Confirmations(context, plan, confirmed, yes, rerun);
        foreach (var name in plan.AutoConfirmed)
        {
            confirmed.Add(name);
        }

        var outcome = await RunChangesAsync(context, plan, confirmed, reason, RerunOf(context, parse, reason, midRun: true), cancellationToken).ConfigureAwait(false);
        Finish(context, plan, outcome);
    }

    private static JsonObject ReadSaved(string path)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw CliErrors.InputInvalid($"{path} is not a plan document.", "Pass a file orvano plan --out wrote.");
        }
        catch (FileNotFoundException)
        {
            throw new CliException("cli.file_not_found", $"There is no plan file at {path}.", "Run orvano plan --out <file> first.", ExitCodes.NotFound);
        }
        catch (JsonException)
        {
            throw CliErrors.InputInvalid($"{path} is not a plan document.", "Pass a file orvano plan --out wrote.");
        }
    }

    // On stderr. With --json only when a question follows, since the person who answers needs to read it (spec 0104, AC-2).
    private static void PrintPlan(CliContext context, ConfigPlan plan, bool asks)
    {
        foreach (var line in plan.TextLines())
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
    }

    // AC-14: names typed or passed, then the question; without a terminal, --yes for any change and every --confirm (spec 0104, AC-3).
    private static void Confirmations(CliContext context, ConfigPlan plan, HashSet<string> confirmed, bool yes, Rerun rerun)
    {
        var names = plan.ConfirmNames;
        var missing = MigrationRunner.AskForMissing(context, "These changes delete data", names, confirmed);
        if (missing.Count > 0 || (!yes && !context.Interactive && plan.NeedsYes))
        {
            var detail = missing.Count == 0 ? $"Nothing was changed: the CLI cannot ask here, so this plan for {plan.Project.Name ?? plan.Project.Id} needs --yes."
                : context.Interactive ? $"Not confirmed: {string.Join(", ", missing.Select(MigrationChanges.Printable))}. Nothing was changed."
                : $"These changes delete data, so they need your confirmation: {string.Join(", ", missing.Select(MigrationChanges.Printable))}.";
            throw CliErrors.ConfirmationRequired(detail, rerun.With(names), plan.ToDocument(dryRun: false));
        }

        if (!yes && context.Interactive && !MigrationRunner.AskYes(context, $"Apply these changes to {plan.Project.Name ?? plan.Project.Id}? [y/N] "))
        {
            throw CliErrors.Interrupted().As("cli.interrupted", "Stopped: nothing was changed.", null, ExitCodes.Interrupted);
        }
    }

    // The command again with the flags of this run (spec 0104, AC-3), always with --yes: the plan was read by then.
    // Once something ran, a saved plan no longer fits the project, so the way on is a look at a new one.
    private static Rerun RerunOf(CliContext context, ParseResult parse, string? reason, bool midRun)
    {
        var flags = new List<(string, string?)>();
        if (parse.GetValue(PlanCommand.SetSecrets))
        {
            flags.Add(("--set-secrets", null));
        }

        if (parse.GetValue(PlanCommand.Deploy))
        {
            flags.Add(("--deploy", null));
        }

        var saved = parse.GetValue(PlanFile);
        if (saved is { } file && !midRun)
        {
            flags.Add(("--plan", file));
        }

        if (reason is not null)
        {
            flags.Add(("--reason", reason));
        }

        flags.Add(("--yes", null));
        return new Rerun(context, Command, flags, saved is not null && midRun ? "orvano plan to see what is left, then " : "");
    }

    private sealed class Outcome
    {
        public List<int> Applied { get; } = [];

        public List<AppliedFile> Migrations { get; } = [];

        public JsonArray Approvals { get; } = [];

        public JsonArray Left { get; } = [];

        public JsonArray WebhooksCreated { get; } = [];

        /// <summary>Everything that ran, in order, for the error of a run that stops (AC-13).</summary>
        public JsonArray Ran { get; } = [];
    }

    private static async Task<Outcome> RunChangesAsync(CliContext context, ConfigPlan plan, HashSet<string> confirmed, string? reason, Rerun rerun, CancellationToken cancellationToken)
    {
        var outcome = new Outcome();
        var migrationsRan = plan.Pending.Count == 0;
        IEnumerable<string> PendingNames() => plan.Pending.Select(p => p.Database.Shown(p.File.File.File));
        var done = new List<string>();
        var all = plan.Changes.ToList();
        for (var i = 0; i <= all.Count; i++)
        {
            var change = i < all.Count ? all[i] : null;
            if (!migrationsRan && (change is null || change.IsDelete || change.Step > 6))
            {
                migrationsRan = true;
                try
                {
                    await MigrationsAsync(context, plan, confirmed, reason, rerun, outcome, done, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is CliException or NotSentException)
                {
                    NotDone(context, done, all.Skip(i).Where(c => c.Who != Who.Person));
                    throw Stopped(e, plan, outcome);
                }
            }

            if (change is null)
            {
                break;
            }

            if (change.Who == Who.Person)
            {
                outcome.Left.Add((JsonNode)new JsonObject { ["change"] = change.Id, ["who"] = Who.Person });
                continue;
            }

            try
            {
                await RunAsync(context, plan, change, reason, outcome, cancellationToken).ConfigureAwait(false);
                outcome.Applied.Add(change.Id);
                outcome.Ran.Add((JsonNode)Named(change));
                done.Add(Short(change));
            }
            catch (CliException e) when (plan.Agent && change.Who == Who.You && !change.Checked && e is { FromApi: true, Status: 403 })
            {
                // AC-19: no check could tell before (a trigger or deploy of a new function, every deploy) that the
                // server keeps this change for a person.
                context.Output.Notice($"This token may not {Short(change)} ({e.Code}). It is left for a person.");
                outcome.Left.Add((JsonNode)new JsonObject { ["change"] = change.Id, ["who"] = Who.Person });
            }
            catch (Exception e) when (e is CliException or NotSentException)
            {
                NotDone(context, done, all.Skip(i).Where(c => c.Who != Who.Person).Select(Short).Concat(migrationsRan ? [] : PendingNames()));
                throw Stopped(e, plan, outcome);
            }
        }

        return outcome;
    }

    // AC-13: what ran and what did not, for --json: each change as the plan names it, each migration file by its name.
    private static CliException Stopped(Exception e, ConfigPlan plan, Outcome outcome)
    {
        var error = e is NotSentException notSent ? notSent.Error : (CliException)e;
        var files = outcome.Migrations.Select(m => m.File).ToHashSet(StringComparer.Ordinal);
        var forPerson = outcome.Left.Select(l => l!["change"]!.GetValue<int>()).ToHashSet();
        var left = plan.Pending.Select(p => p.Database.Shown(p.File.File.File)).Where(f => !files.Contains(f)).Select(f => (JsonNode)new JsonObject { ["file"] = f })
            .Concat(plan.Changes.Where(c => !outcome.Applied.Contains(c.Id)).Select(c =>
            {
                var named = Named(c);
                named["who"] = forPerson.Contains(c.Id) ? Who.Person : c.Who;
                return (JsonNode)named;
            }));
        error.Progress = (outcome.Ran, new JsonArray([.. left]));
        return error;
    }

    private static JsonObject Named(ConfigChange change) =>
        new() { ["change"] = change.Id, ["action"] = change.Action, ["section"] = change.Section, ["key"] = change.Key };

    private static void NotDone(CliContext context, List<string> done, IEnumerable<ConfigChange> left) => NotDone(context, done, left.Select(Short));

    private static void NotDone(CliContext context, List<string> done, IEnumerable<string> left)
    {
        context.Output.Notice($"Done before this failure: {(done.Count == 0 ? "nothing" : string.Join(", ", done))}.");
        var rest = left.ToList();
        context.Output.Notice($"Not done: {(rest.Count == 0 ? "nothing" : string.Join(", ", rest))}. Run {Command} again to finish.");
    }

    private static string Short(ConfigChange change) => $"{change.Action} {change.Section}{(change.Key is null ? "" : " " + change.Key)}";

    private static async Task RunAsync(CliContext context, ConfigPlan plan, ConfigChange change, string? reason, Outcome outcome, CancellationToken cancellationToken)
    {
        var api = plan.Api;
        var project = plan.Project;
        context.Output.Notice(Progress(change));
        if (change.Action == ChangeAction.Deploy)
        {
            var (function, folder, _) = change.Deploy!.Value;
            await DbCommands.InProjectAsync(project, () => FunctionCommands.DeployFolderAsync(context, api, project, function, folder, cancellationToken)).ConfigureAwait(false);
            return;
        }

        var body = change.Body;
        if (change.Action == ChangeAction.RequestDelete)
        {
            body = new JsonObject { ["reason"] = reason };
        }

        RawAnswer answer = null!;
        await DbCommands.InProjectAsync(project, async () =>
            answer = await api.RawAsync(change.Method!, change.Path!, ConfigPlanner.Content(body), new CallOptions { Project = project.Id }, cancellationToken)
                .ConfigureAwait(false)).ConfigureAwait(false);

        if (change.Action == ChangeAction.RequestDelete)
        {
            var approval = OperationOutput.ParseObject(answer, api.BaseUrl)["pending_approval"]?["id"]?.GetValue<string>();
            outcome.Approvals.Add((JsonNode)new JsonObject { ["change"] = change.Id, ["approval_id"] = approval });
        }
        else if (change.Section == ConfigSections.Webhooks && change.Action == ChangeAction.Create)
        {
            // AC-18: the signing secret in this answer is never kept, printed or logged.
            var id = OperationOutput.ParseObject(answer, api.BaseUrl)["id"]?.GetValue<string>();
            outcome.WebhooksCreated.Add((JsonNode)new JsonObject { ["id"] = id, ["url"] = change.Key });
        }
    }

    private static string Progress(ConfigChange change) => change.Action switch
    {
        ChangeAction.Create => $"Creating {change.Section} {change.Key}...",
        ChangeAction.Update => $"Updating {change.Section}{(change.Key is null ? "" : " " + change.Key)}...",
        ChangeAction.Delete => $"Deleting {change.Section} {change.Key}...",
        ChangeAction.Deploy => $"Deploying functions/{change.Deploy?.Function} from {change.Deploy?.Written}...",
        _ => $"Requesting approval to delete {change.Section} {change.Key}...",
    };

    // AC-15: each pending file as db migrate up runs it, default's first, then each other database's by name (spec 0094,
    // AC-23); a pending approval stops here on purpose.
    private static async Task MigrationsAsync(CliContext context, ConfigPlan plan, HashSet<string> confirmed, string? reason, Rerun rerun, Outcome outcome, List<string> done,
        CancellationToken cancellationToken)
    {
        foreach (var (database, file) in plan.Pending)
        {
            var shown = database.Shown(file.File.File);
            if (file.OutOfOrder)
            {
                context.Output.Notice($"Warning: {shown} sorts before a migration the project already applied. Applying it anyway.");
            }

            context.Output.Notice($"Applying {shown}...");
            AppliedFile? ran = null;
            PendingFileApproval? waits = null;
            await DbCommands.InProjectAsync(plan.Project, async () =>
                (ran, waits) = await MigrationRunner.ApplyAsync(context, plan.Api, plan.Project, database.Database, file, confirmed, reason, rerun, cancellationToken)
                    .ConfigureAwait(false))
                .ConfigureAwait(false);
            if (waits is not null)
            {
                context.Output.Notice($"pending_approval: {waits.PendingApproval.Id}");
                context.Output.Notice("A person must approve this in the console (AI, Approvals). Nothing after it was changed; run orvano apply again once it is decided.");
                throw CliErrors.ApprovalPending([.. outcome.Migrations], waits with { File = shown }, Command);
            }

            outcome.Migrations.Add(ran! with { File = shown });
            outcome.Ran.Add(JsonSerializer.SerializeToNode(outcome.Migrations[^1], CliJsonContext.Default.AppliedFile));
            done.Add(shown);
        }
    }

    private static void Finish(CliContext context, ConfigPlan plan, Outcome outcome)
    {
        var result = new JsonObject
        {
            ["project"] = new JsonObject { ["id"] = plan.Project.Id, ["name"] = plan.Project.Name },
            ["applied"] = new JsonArray([.. outcome.Applied.Select(id => (JsonNode)id)]),
            ["migrations"] = new JsonArray([.. outcome.Migrations.Select(m => JsonSerializer.SerializeToNode(m, CliJsonContext.Default.AppliedFile))]),
            ["approvals"] = outcome.Approvals,
            ["left"] = outcome.Left,
            ["webhooks_created"] = outcome.WebhooksCreated,
            ["secrets"] = new JsonObject { ["missing"] = new JsonArray([.. plan.Diff.MissingSecrets.Select(n => (JsonNode)n)]) },
            ["dry_run"] = false,
        };

        context.Output.Result(result, output =>
        {
            if (!plan.HasWork)
            {
                output.WriteLine("Nothing to apply.");
            }
            else
            {
                output.WriteLine($"Applied {outcome.Applied.Count} change{(outcome.Applied.Count == 1 ? "" : "s")} and {outcome.Migrations.Count} migration file{(outcome.Migrations.Count == 1 ? "" : "s")} to {plan.Project.Name ?? plan.Project.Id}.");
            }

            if (outcome.Migrations.Count > 0 && MigrationChanges.ClosedText(plan.ClosedNames) is { } closed)
            {
                output.WriteLine($"Note: {closed}");
            }

            foreach (var hook in outcome.WebhooksCreated.OfType<JsonObject>())
            {
                output.WriteLine(plan.Agent
                    ? $"Webhook {hook["id"]} was created with a new signing secret. Ask a person to run orvano webhooks rotate-secret {hook["id"]} to get a secret they can see."
                    : $"Webhook {hook["id"]} was created with a new signing secret. Run orvano webhooks rotate-secret {hook["id"]} to get a secret you can see.");
            }

            foreach (var approval in outcome.Approvals.OfType<JsonObject>())
            {
                output.WriteLine($"Change {approval["change"]} waits for a person's approval: {approval["approval_id"]}.");
            }

            foreach (var left in outcome.Left.OfType<JsonObject>())
            {
                var change = plan.Changes.First(c => c.Id == left["change"]!.GetValue<int>());
                output.WriteLine($"Left for a person: {Short(change)}.");
            }
        });

        foreach (var name in plan.Diff.MissingSecrets)
        {
            context.Output.Notice($"Missing secret {name}: run orvano secrets set {name}.");
        }

        if (plan.Agent)
        {
            if (outcome.Approvals.Count > 0)
            {
                throw CliErrors.ApprovalsPending(outcome.Approvals.Count);
            }

            if (outcome.Left.Count > 0 || plan.State.Skipped.Count > 0)
            {
                throw CliErrors.PersonRequired(outcome.Left.Count + plan.State.Skipped.Count);
            }
        }
    }
}
