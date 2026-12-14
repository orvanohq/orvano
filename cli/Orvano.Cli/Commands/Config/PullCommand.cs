using System.CommandLine;
using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Commands.Functions;
using Orvano.Cli.Core;
using Orvano.Wire.Config;

namespace Orvano.Cli.Commands.Config;

/// <summary>
/// <c>orvano pull [--force]</c> (spec 0075, AC-25): writes the linked project's setup into <c>orvano.json</c>, then
/// runs <c>orvano db pull</c>. Secrets become environment references; nothing secret is written.
/// </summary>
internal static class PullCommand
{
    private static readonly Option<bool> Force = new("--force") { Description = "Replace an existing orvano.json without asking." };

    public static Command Create(CliHost host)
    {
        var command = new Command("pull", "Write the project's setup into orvano.json and its applied migrations into orvano/migrations/.") { Force };
        command.SetAction(Cli.Action(host, RunAsync));
        return command;
    }

    private static async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var root = context.Root;
        var path = root.ConfigPath;
        var files = MigrationFiles.Read(root.MigrationsFolder);
        if (File.Exists(path) && !context.DryRun && !parse.GetValue(Force))
        {
            if (!context.Interactive)
            {
                throw CliErrors.FileExists(path);
            }

            var answer = context.Ask("Replace orvano.json? [y/N] ")?.Trim();
            if (!string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) && !string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
            {
                throw CliErrors.Interrupted().As("cli.interrupted", "Stopped: orvano.json was not replaced.", null, ExitCodes.Interrupted);
            }
        }

        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var agent = context.ResolveCredential(context.ResolveInstance()).IsAgent;
        ProjectState state = null!;
        JsonObject migrations = null!;
        await DbCommands.InProjectAsync(project, async () =>
        {
            state = await ProjectState.ReadAsync(api, project, agent, ConfigSections.All.ToHashSet(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
            migrations = state.Applied is { } applied
                ? await DbPullCommand.PullAsync(context, api, project, files, applied, cancellationToken).ConfigureAwait(false)
                : new JsonObject { ["written"] = new JsonArray(), ["dry_run"] = context.DryRun };
        }).ConfigureAwait(false);

        var export = ConfigExport.Build(state.Answers);
        var text = ConfigExport.Write(export.Document);
        if (!context.DryRun)
        {
            ConfigFile.WriteText(path, text);
        }

        var result = new JsonObject
        {
            ["file"] = path,
            ["written"] = !context.DryRun,
            ["skipped"] = new JsonArray([.. state.Skipped.Select(s => (JsonNode)new JsonObject { ["section"] = s.Section, ["code"] = s.Code })]),
            ["env"] = new JsonArray([.. export.Env.Select(e => (JsonNode)e)]),
            ["migrations"] = migrations,
            ["dry_run"] = context.DryRun,
        };
        if (context.DryRun)
        {
            result["document"] = export.Document.DeepClone();
        }

        context.Output.Result(result, output =>
        {
            if (context.DryRun)
            {
                output.Write(text);
                output.WriteLine("Dry run: orvano.json was not written.");
            }
            else
            {
                output.WriteLine($"Wrote {path}.");
            }

            DbPullCommand.Print(output, migrations);
            foreach (var skipped in state.Skipped)
            {
                output.WriteLine($"Skipped {skipped.Section}: this token cannot read it ({skipped.Code}).");
            }

            foreach (var variable in export.Env)
            {
                output.WriteLine($"Set {variable} before you apply these files to another project.");
            }

            if (export.Document["functions"] is JsonObject { Count: > 0 })
            {
                output.WriteLine("Function code is not pulled: add source to each function to deploy it with orvano apply.");
            }
        });
    }
}
