using System.CommandLine;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Skills;

/// <summary>
/// <c>orvano skills install|update</c> (spec 0078, AC-10 to AC-17): they parse the flags and call
/// <see cref="SkillInstaller.Run"/>. The generated <c>skills list</c> and <c>skills get</c> join this command (AC-23).
/// </summary>
internal static class SkillCommands
{
    public const string Description = "Orvano skills: read them from the server, or install them for your coding agent.";

    private static readonly Option<string[]> Agent = CreateAgent();

    private static readonly Option<string?> Dir = new("--dir")
    {
        Description = "The project folder to write in. Defaults to the folder with .orvano/, orvano/ or orvano.json above you, else the git repository's root, else this folder.",
    };

    private static readonly Option<bool> Force = new("--force")
    {
        Description = "Replace skills you edited or that Orvano did not write, and remove edited skills Orvano no longer ships.",
    };

    public static Command Create(CliHost host)
    {
        var install = new Command("install", "Write the Orvano skills where your coding agent reads them, stamped with this CLI's version.")
        {
            Agent,
            Dir,
            Force,
        };
        install.SetAction(Cli.Action(host, (context, parse, _) => RunAsync(context, parse, SkillInstallMode.Install)));

        var update = new Command("update", "Refresh the installed Orvano skills to this CLI's version, keeping any you edited.")
        {
            Agent,
            Dir,
            Force,
        };
        update.SetAction(Cli.Action(host, (context, parse, _) => RunAsync(context, parse, SkillInstallMode.Update)));

        return new Command("skills", Description) { install, update };
    }

    private static Option<string[]> CreateAgent()
    {
        var option = new Option<string[]>("--agent")
        {
            Description = $"The agent to install for: {string.Join(", ", SkillAgents.Ids)}. Repeat it for several. Defaults to the agents this project shows signs of, else agents (AGENTS.md and .agents/skills/).",
            AllowMultipleArgumentsPerToken = false,
        };
        option.AcceptOnlyFromAmong([.. SkillAgents.Ids]);
        return option;
    }

    private static Task RunAsync(CliContext context, ParseResult parse, SkillInstallMode mode)
    {
        var dir = parse.GetValue(Dir);
        string root;
        if (dir is not null)
        {
            root = Path.GetFullPath(dir, context.Host.WorkingDirectory);
            if (!Directory.Exists(root))
            {
                throw CliErrors.InputInvalid($"{dir} is not a folder.", "Pass --dir with a folder that exists, such as the root of your app.");
            }
        }
        else
        {
            root = SkillAgents.FindRoot(context.Host.WorkingDirectory);
        }

        var agents = (parse.GetValue(Agent) ?? []).Select(id => SkillAgents.Parse(id) ?? throw CliErrors.Usage($"{id} is not an agent.")).ToList();
        var result = SkillInstaller.Run(new SkillInstallRequest(root, agents, mode, parse.GetValue(Force), context.DryRun, context.Host.Version));
        SkillOutput.Write(context, result);
        return Task.CompletedTask;
    }
}
