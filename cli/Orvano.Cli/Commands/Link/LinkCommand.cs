using System.CommandLine;
using System.Globalization;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Link;

/// <summary>
/// <c>orvano link [--project &lt;id or name&gt;]</c> (spec 0031, AC-14): picks a project and writes
/// <c>.orvano/link.json</c> (and <c>.orvano/.gitignore</c>) at the project root.
/// </summary>
internal static class LinkCommand
{
    public static Command Create(CliHost host)
    {
        var command = new Command("link", "Link this folder to a project, so project commands know where to act. Writes .orvano/link.json.");
        command.SetAction(Cli.Action(host, RunAsync));
        return command;
    }

    private static async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        using var api = context.Api(instance, credential);

        var given = context.ProjectFlag is { Length: > 0 } flag ? flag : context.Env("ORVANO_PROJECT");
        ProjectRef project;
        if (credential.IsAgent)
        {
            // Spec 0033, AC-23: an agent token links its own project, and refuses any other.
            var agent = await CliContext.CurrentAgentAsync(api, cancellationToken).ConfigureAwait(false);
            if (given is not null && given != agent.Project.Id && given != agent.Project.Name)
            {
                throw CliErrors.ProjectMismatch(given, agent.Project.Id);
            }

            project = new ProjectRef(agent.Project.Id, agent.Project.Name);
        }
        else if (given is not null)
        {
            project = Pick(await CliContext.ListProjectsAsync(api, cancellationToken).ConfigureAwait(false), given);
        }
        else if (context.Interactive)
        {
            project = Choose(context, await CliContext.ListProjectsAsync(api, cancellationToken).ConfigureAwait(false));
        }
        else
        {
            throw CliErrors.InputRequired("Which project? Nobody is here to pick one.", "--project");
        }

        var link = new LinkFile(1, instance.Url, project.Id, project.Name ?? project.Id);
        if (!context.DryRun)
        {
            context.Root.WriteLink(link);
        }

        var result = new LinkResult(context.DryRun ? true : null, instance.Url, project, context.Root.LinkPath);
        context.Output.Result(result, CliJsonContext.Default.LinkResult, text => text.WriteLine(context.DryRun
            ? $"Dry run: would link {result.Path} to {project.Name} ({project.Id}) on {instance.Url}. Nothing was written."
            : $"Linked this folder to {project.Name} ({project.Id}) on {instance.Url}. Saved {result.Path}."));
    }

    // An ID must be one of your projects (the list is every project you can see); a name must match exactly once.
    private static ProjectRef Pick(IReadOnlyList<ProjectBody> projects, string given)
    {
        if (given.StartsWith("prj_", StringComparison.Ordinal))
        {
            return projects.FirstOrDefault(p => p.Id == given) is { } byId
                ? new ProjectRef(byId.Id, byId.Name)
                : throw CliErrors.ProjectNotFound(given);
        }

        return CliContext.FindByName(projects, given);
    }

    private static ProjectRef Choose(CliContext context, IReadOnlyList<ProjectBody> projects)
    {
        if (projects.Count == 0)
        {
            throw CliErrors.ProjectNotFound("in this organization", null)
                .As("cli.project_not_found", "This organization has no projects yet.", "Create one in the console, then run orvano link again.", ExitCodes.NotFound);
        }

        var lines = projects.Select((p, i) => $"  {i + 1}. {p.Name} ({p.Id})");
        var answer = context.Ask($"Pick a project:\n{string.Join('\n', lines)}\nNumber: ")?.Trim();
        return int.TryParse(answer, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= projects.Count
            ? new ProjectRef(projects[number - 1].Id, projects[number - 1].Name)
            : throw CliErrors.Usage($"{answer} is not one of the numbers shown.", "Run orvano link again, or pass --project.");
    }
}
