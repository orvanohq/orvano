using System.CommandLine;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Realtime;

/// <summary>
/// <c>orvano realtime rules list|create|update|delete</c> (spec 0044, AC-15): who may join and who may send in the
/// presence and broadcast rooms of the project in use. The server decides who may change them.
/// </summary>
internal static class RoomRuleCommands
{
    private const string Path = "/v1/realtime/room_rules";

    private static Option<string?> JoinOption() => new("--join")
    {
        Description = "Who may subscribe, separated by commas: any, guests, users, owner, user:usr_..., label:<label>. An empty value allows nobody. Left out on create: users.",
    };

    private static Option<string?> SendOption() => new("--send")
    {
        Description = "Who may track presence and broadcast, in the same form. Left out on create: users.",
    };

    private static Argument<string> Prefix() => new("prefix") { Description = "* for every room, or 1 to 8 room segments joined by dots, such as chat or doc.team1." };

    public static Command Create(CliHost host)
    {
        var list = new Command("list", "List the project's room rules, ordered by prefix.");
        list.SetAction(Cli.Action(host, ListAsync));

        var createPrefix = Prefix();
        var createJoin = JoinOption();
        var createSend = SendOption();
        var create = new Command("create", "Add a room rule for a prefix.") { createPrefix, createJoin, createSend };
        create.SetAction(Cli.Action(host, (context, parse, ct) =>
            CreateAsync(context, parse.GetValue(createPrefix)!, parse.GetValue(createJoin), parse.GetValue(createSend), ct)));

        var updatePrefix = Prefix();
        var updateJoin = JoinOption();
        var updateSend = SendOption();
        var update = new Command("update", "Change a room rule's join or send list; a list left out stays.") { updatePrefix, updateJoin, updateSend };
        update.SetAction(Cli.Action(host, (context, parse, ct) =>
            UpdateAsync(context, parse.GetValue(updatePrefix)!, parse.GetValue(updateJoin), parse.GetValue(updateSend), ct)));

        var deletePrefix = Prefix();
        var delete = new Command("delete", "Delete a room rule: its rooms fall back to a shorter prefix, the * rule or the default.") { deletePrefix };
        delete.SetAction(Cli.Action(host, (context, parse, ct) => DeleteAsync(context, deletePrefix, parse, ct)));

        var rules = new Command("rules", "Who may join and send in presence and broadcast rooms. With no rule, signed in users may.") { list, create, update, delete };
        return new Command("realtime", "Realtime settings of the project in use.") { rules };
    }

    /// <summary>A comma separated list; an empty value is the empty list.</summary>
    internal static string[]? ListOf(string? text) =>
        text?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static async Task<(ApiClient Api, ProjectRef Project)> StartAsync(CliContext context, CancellationToken cancellationToken)
    {
        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        var api = context.Api(instance, credential);
        try
        {
            var project = await context.ResolveProjectAsync(api, instance, cancellationToken, credential).ConfigureAwait(false);
            return (api, project);
        }
        catch
        {
            api.Dispose();
            throw;
        }
    }

    private static string RulePath(string prefix) => $"{Path}/{Uri.EscapeDataString(prefix)}";

    private static async Task ListAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var (api, project) = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using (api)
        {
            var all = new List<RoomRuleBody>();
            await DbCommands.InProjectAsync(project, async () =>
            {
                string? cursor = null;
                do
                {
                    var path = $"{Path}?limit=200{(cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}")}";
                    var page = await api.GetAsync(path, CliJsonContext.Default.RoomRulePage, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false);
                    all.AddRange(page.Data);
                    cursor = page.NextCursor;
                }
                while (cursor is not null);
            }).ConfigureAwait(false);

            context.Output.Result(new RoomRuleListResult(project, all), CliJsonContext.Default.RoomRuleListResult, output =>
            {
                if (all.Count == 0)
                {
                    output.WriteLine($"No room rules in {project.Name ?? project.Id}: signed in users may join and send in every room.");
                    return;
                }

                output.WriteLine("PREFIX\tJOIN\tSEND");
                foreach (var rule in all)
                {
                    output.WriteLine(string.Join('\t', rule.Prefix, Show(rule.Join), Show(rule.Send)));
                }

                if (!all.Any(r => r.Prefix == "*"))
                {
                    output.WriteLine("Rooms no rule matches: users may join and send.");
                }
            });
        }
    }

    private static async Task CreateAsync(CliContext context, string prefix, string? joinText, string? sendText, CancellationToken cancellationToken)
    {
        var request = new CreateRoomRuleRequest(prefix, ListOf(joinText), ListOf(sendText));
        var (api, project) = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using (api)
        {
            RoomRuleBody? rule = null;
            await DbCommands.InProjectAsync(project, async () =>
            {
                rule = context.DryRun
                    ? await api.DryRunAsync(HttpMethod.Post, Path, request, CliJsonContext.Default.CreateRoomRuleRequest, CliJsonContext.Default.RoomRuleBody,
                        DbCommands.InProject(project), cancellationToken).ConfigureAwait(false)
                    : await api.PostAsync(Path, request, CliJsonContext.Default.CreateRoomRuleRequest, CliJsonContext.Default.RoomRuleBody,
                        DbCommands.InProject(project), cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
            Report(context, project, rule ?? throw CliErrors.Unexpected("The server answered no room rule."), "create");
        }
    }

    private static async Task UpdateAsync(CliContext context, string prefix, string? joinText, string? sendText, CancellationToken cancellationToken)
    {
        var join = ListOf(joinText);
        var send = ListOf(sendText);
        if (join is null && send is null)
        {
            throw CliErrors.Usage("orvano realtime rules update needs --join or --send.", "Pass the list to change, such as --send users.");
        }

        var request = new UpdateRoomRuleRequest(join, send);
        var (api, project) = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using (api)
        {
            RoomRuleBody? rule = null;
            await DbCommands.InProjectAsync(project, async () =>
            {
                rule = context.DryRun
                    ? await api.DryRunAsync(HttpMethod.Patch, RulePath(prefix), request, CliJsonContext.Default.UpdateRoomRuleRequest, CliJsonContext.Default.RoomRuleBody,
                        DbCommands.InProject(project), cancellationToken).ConfigureAwait(false)
                    : await api.CallAsync(HttpMethod.Patch, RulePath(prefix), request, CliJsonContext.Default.UpdateRoomRuleRequest, CliJsonContext.Default.RoomRuleBody,
                        DbCommands.InProject(project), cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
            Report(context, project, rule ?? throw CliErrors.Unexpected("The server answered no room rule."), "update");
        }
    }

    private static async Task DeleteAsync(CliContext context, Argument<string> prefixArgument, ParseResult parse, CancellationToken cancellationToken)
    {
        var prefix = parse.GetValue(prefixArgument)!;
        var (api, project) = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using (api)
        {
            await DbCommands.InProjectAsync(project, () =>
                api.DeleteAsync(RulePath(prefix), DbCommands.InProject(project) with { DryRun = context.DryRun }, cancellationToken)).ConfigureAwait(false);

            var result = new RoomRuleDeleteResult(context.DryRun ? true : null, project, prefix, !context.DryRun);
            context.Output.Result(result, CliJsonContext.Default.RoomRuleDeleteResult, output => output.WriteLine(context.DryRun
                ? $"Dry run: the server would delete the room rule {prefix}. Nothing was deleted."
                : "deleted: true"));
        }
    }

    private static void Report(CliContext context, ProjectRef project, RoomRuleBody rule, string verb)
    {
        var result = new RoomRuleResult(context.DryRun ? true : null, project, rule);
        context.Output.Result(result, CliJsonContext.Default.RoomRuleResult, output =>
        {
            var prefix = context.DryRun ? $"Dry run: the server would {verb} " : "";
            output.WriteLine($"{prefix}{rule.Prefix}: join {Show(rule.Join)}; send {Show(rule.Send)}{(context.DryRun ? ". Nothing was changed." : "")}");
        });
    }

    private static string Show(IReadOnlyList<string> principals) => principals.Count == 0 ? "(nobody)" : string.Join(",", principals);
}
