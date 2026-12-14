using System.CommandLine;
using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Commands.Functions;
using Orvano.Cli.Core;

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
        var agent = context.ResolveCredential(context.ResolveInstance()).IsAgent;
        var pulled = await ConfigPull.ReadAsync(context, api, session.Project, agent, files, cancellationToken).ConfigureAwait(false);
        if (!context.DryRun)
        {
            ConfigFile.WriteText(path, pulled.Text);
        }

        var result = new JsonObject { ["file"] = path, ["written"] = !context.DryRun };
        foreach (var (key, value) in pulled.Fields())
        {
            result[key] = value!.DeepClone();
        }

        result["dry_run"] = context.DryRun;
        if (context.DryRun)
        {
            result["document"] = pulled.Export.Document.DeepClone();
        }

        context.Output.Result(result, output =>
        {
            if (context.DryRun)
            {
                output.Write(pulled.Text);
                output.WriteLine("Dry run: orvano.json was not written.");
            }
            else
            {
                output.WriteLine($"Wrote {path}.");
            }

            pulled.Print(output);
        });
    }
}
