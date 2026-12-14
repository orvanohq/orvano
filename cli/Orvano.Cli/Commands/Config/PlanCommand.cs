using System.CommandLine;
using System.Text.Json.Nodes;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Config;

/// <summary>
/// <c>orvano plan [--check] [--out &lt;file&gt;]</c> (spec 0075, AC-7 to AC-12): what <c>orvano apply</c> would change to
/// make the linked project match <c>orvano.json</c> and the migration files. Changes nothing.
/// </summary>
internal static class PlanCommand
{
    private static readonly Option<bool> Check = new("--check") { Description = "Exit 7 when the project differs from your files (for CI)." };

    private static readonly Option<string?> Out = new("--out") { Description = "Also write the plan document to this file, for orvano apply --plan." };

    internal static readonly Option<bool> SetSecrets = new("--set-secrets")
    {
        Description = "Send OAuth provider secrets from the environment again, even when the project has them.",
    };

    internal static readonly Option<bool> Deploy = new("--deploy") { Description = "Deploy every function that has a source folder, not only new ones." };

    public static Command Create(CliHost host)
    {
        var command = new Command("plan", "Show what orvano apply would change to make the project match orvano.json and your migration files.")
        {
            Check, Out, SetSecrets, Deploy,
        };
        command.SetAction(Cli.Action(host, RunAsync));
        return command;
    }

    private static async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var outPath = parse.GetValue(Out) is { } given ? Path.GetFullPath(given, context.Host.WorkingDirectory) : null;
        if (outPath is not null && Directory.Exists(outPath))
        {
            throw CliErrors.InputInvalid($"--out names a folder: {outPath}.", "Pass a file path, such as plan.json.");
        }

        using var plan = await ConfigPlanner.BuildAsync(context, new ConfigPlanner.Options(parse.GetValue(SetSecrets), parse.GetValue(Deploy)), cancellationToken)
            .ConfigureAwait(false);
        var document = plan.ToDocument(context.DryRun);
        if (outPath is not null && !context.DryRun)
        {
            ConfigFile.WriteText(outPath, ConfigFile_Json(document));
        }

        context.Output.Result(document, output =>
        {
            foreach (var line in plan.TextLines())
            {
                output.WriteLine(line);
            }
        });

        if (ConfigPlanner.RefusalError(plan) is { } refused)
        {
            throw refused;
        }

        if (parse.GetValue(Check))
        {
            var drift = plan.Changes.Count + plan.Pending.Count + plan.NotInFiles.Count + plan.Diff.MissingSecrets.Count;
            if (drift > 0)
            {
                throw CliErrors.DriftDetected($"{plan.Changes.Count} change{(plan.Changes.Count == 1 ? "" : "s")}, {plan.Pending.Count} pending migration file{(plan.Pending.Count == 1 ? "" : "s")}, "
                    + $"{plan.NotInFiles.Count} migration{(plan.NotInFiles.Count == 1 ? "" : "s")} not in your files and {plan.Diff.MissingSecrets.Count} missing secret{(plan.Diff.MissingSecrets.Count == 1 ? "" : "s")}");
            }
        }
    }

    private static string ConfigFile_Json(JsonObject document) => document.ToJsonString(Output.Relaxed) + "\n";
}
