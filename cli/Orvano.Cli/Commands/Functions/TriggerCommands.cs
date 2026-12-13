using System.CommandLine;
using System.Globalization;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Functions;

/// <summary>
/// <c>orvano functions triggers list|add|remove</c> (spec 0064, AC-21): a function's event and cron triggers. The server
/// decides who may change them; an agent token without the <c>admin</c> scope cannot add one.
/// </summary>
internal static class TriggerCommands
{
    public static Command Create(CliHost host)
    {
        var listName = Name();
        var list = new Command("list", "List a function's triggers, oldest first, with each one's next run and last run.") { listName };
        list.SetAction(Cli.Action(host, (context, parse, ct) => ListAsync(context, parse.GetValue(listName)!, ct)));

        var addName = Name();
        var events = new Option<string[]>("--event")
        {
            Description = "An event pattern that fires the function, such as user.created or storage.file.*. Repeat for more.",
            AllowMultipleArgumentsPerToken = false,
        };
        var cron = new Option<string?>("--cron") { Description = "A five field cron line, such as \"0 3 * * *\", that runs the function on a schedule." };
        var zone = new Option<string?>("--time-zone") { Description = "The IANA time zone the cron line is read in, such as Europe/Berlin. Default UTC." };
        var description = new Option<string?>("--description") { Description = "A note about the trigger, up to 200 characters." };
        var disabled = new Option<bool>("--disabled") { Description = "Add the trigger turned off." };
        var add = new Command("add", "Add an event trigger (--event) or a cron trigger (--cron) to a function.") { addName, events, cron, zone, description, disabled };
        add.SetAction(Cli.Action(host, (context, parse, ct) => AddAsync(context, parse.GetValue(addName)!, parse.GetValue(events) ?? [], parse.GetValue(cron),
            parse.GetValue(zone), parse.GetValue(description), parse.GetValue(disabled), ct)));

        var removeName = Name();
        var trigger = new Argument<string>("trigger") { Description = "The trigger (trg_...), as orvano functions triggers list shows it." };
        var remove = new Command("remove", "Remove a trigger. Its queued firings and its schedule go with it.") { removeName, trigger };
        remove.SetAction(Cli.Action(host, (context, parse, ct) => RemoveAsync(context, parse.GetValue(removeName)!, parse.GetValue(trigger)!, ct)));

        return new Command("triggers", "A function's event and cron triggers.") { list, add, remove };
    }

    private static Argument<string> Name() => new("name") { Description = "The function's name." };

    private static string TriggersPath(string name) => $"/v1/functions/{Uri.EscapeDataString(name)}/triggers";

    private static async Task ListAsync(CliContext context, string name, CancellationToken cancellationToken)
    {
        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        TriggerList? listed = null;
        await DbCommands.InProjectAsync(project, async () =>
            listed = await api.GetAsync(TriggersPath(name), CliJsonContext.Default.TriggerList, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false))
            .ConfigureAwait(false);

        var data = listed?.Data ?? [];
        context.Output.Result(new TriggerListResult(project, name, data), CliJsonContext.Default.TriggerListResult, output =>
        {
            if (data.Count == 0)
            {
                output.WriteLine($"{name} has no triggers. Add one with: orvano functions triggers add {name} --event user.created");
                return;
            }

            output.WriteLine("ID\tKIND\tON\tENABLED\tNEXT RUN\tLAST RUN");
            foreach (var t in data)
            {
                output.WriteLine(string.Join('\t', t.Id, t.Kind, On(t), t.Enabled ? "yes" : "no",
                    t.NextRunAt?.ToString("u", CultureInfo.InvariantCulture) ?? "-", Last(t)));
            }
        });
    }

    private static async Task AddAsync(CliContext context, string name, string[] events, string? cron, string? zone, string? description, bool disabled,
        CancellationToken cancellationToken)
    {
        if ((events.Length == 0) == (cron is null))
        {
            throw CliErrors.Usage("Pass --event or --cron, not both and not neither.", "An event trigger takes one or more --event; a cron trigger one --cron.");
        }

        if (zone is not null && cron is null)
        {
            throw CliErrors.Usage("--time-zone goes with --cron.");
        }

        var request = cron is null
            ? new CreateTriggerRequest("event", events, null, null, description, disabled ? false : null)
            : new CreateTriggerRequest("cron", null, cron, zone, description, disabled ? false : null);
        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        TriggerBody? created = null;
        await DbCommands.InProjectAsync(project, async () =>
        {
            created = context.DryRun
                ? await api.DryRunAsync(HttpMethod.Post, TriggersPath(name), request, CliJsonContext.Default.CreateTriggerRequest, CliJsonContext.Default.TriggerBody,
                    DbCommands.InProject(project), cancellationToken).ConfigureAwait(false)
                : await api.PostAsync(TriggersPath(name), request, CliJsonContext.Default.CreateTriggerRequest, CliJsonContext.Default.TriggerBody,
                    DbCommands.InProject(project), cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

        context.Output.Result(new TriggerResult(context.DryRun ? true : null, project, name, created), CliJsonContext.Default.TriggerResult, output =>
        {
            if (context.DryRun || created is null)
            {
                output.WriteLine($"Dry run: the server would add a {request.Kind} trigger to {name}. Nothing was added.");
                return;
            }

            output.WriteLine(created.NextRunAt is { } next
                ? $"Added {created.Id} to {name}: {On(created)}. Next run {next.ToString("u", CultureInfo.InvariantCulture)}."
                : $"Added {created.Id} to {name}: {On(created)}.");
        });
    }

    private static async Task RemoveAsync(CliContext context, string name, string trigger, CancellationToken cancellationToken)
    {
        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        await DbCommands.InProjectAsync(project, () =>
            api.DeleteAsync($"{TriggersPath(name)}/{Uri.EscapeDataString(trigger)}", DbCommands.InProject(project) with { DryRun = context.DryRun }, cancellationToken))
            .ConfigureAwait(false);

        context.Output.Result(new TriggerRemoveResult(context.DryRun ? true : null, project, name, trigger, !context.DryRun), CliJsonContext.Default.TriggerRemoveResult,
            output => output.WriteLine(context.DryRun
                ? $"Dry run: the server would remove the trigger {trigger} from {name}. Nothing was removed."
                : $"Removed the trigger {trigger} from {name}."));
    }

    private static string On(TriggerBody trigger) => trigger.Kind == "cron"
        ? $"{trigger.Cron} ({trigger.TimeZone})"
        : string.Join(",", trigger.Events ?? []);

    private static string Last(TriggerBody trigger) => trigger.LastRun is { } run
        ? $"{run.Outcome} at {run.StartedAt.ToString("u", CultureInfo.InvariantCulture)}"
        : "none";
}
