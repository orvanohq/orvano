using System.CommandLine;
using System.Globalization;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Functions;

/// <summary>
/// <c>orvano functions github show|link|unlink|deploy</c> (spec 0066, AC-15): where a function deploys from on GitHub.
/// The server decides who may do what; an agent token runs every command but <c>unlink</c>.
/// </summary>
internal static class GitHubCommands
{
    public static Command Create(CliHost host)
    {
        var showName = Name();
        var show = new Command("show", "Show the repository, branch and folder a function deploys from, and its newest build from GitHub.") { showName };
        show.SetAction(Cli.Action(host, (context, parse, ct) => ShowAsync(context, parse.GetValue(showName)!, ct)));

        var linkName = Name();
        var repo = new Option<string>("--repo") { Description = "The repository as owner/name. The instance's GitHub App must be installed on it.", Required = true };
        var branch = new Option<string>("--branch") { Description = "The branch whose pushes build and deploy the function.", Required = true };
        var folder = new Option<string?>("--folder") { Description = "The function's folder in the repository. Default the repository's root." };
        var link = new Command("link", "Link a function to a GitHub repository, branch and folder. Pushes to the branch then build and deploy it.")
        {
            linkName, repo, branch, folder,
        };
        link.SetAction(Cli.Action(host, (context, parse, ct) => LinkAsync(context, parse.GetValue(linkName)!, parse.GetValue(repo)!, parse.GetValue(branch)!,
            parse.GetValue(folder), ct)));

        var unlinkName = Name();
        var unlink = new Command("unlink", "Remove a function's GitHub link. Pushes no longer deploy it; its builds and deployments stay.") { unlinkName };
        unlink.SetAction(Cli.Action(host, (context, parse, ct) => UnlinkAsync(context, parse.GetValue(unlinkName)!, ct)));

        var deployName = Name();
        var noWait = new Option<bool>("--no-wait") { Description = "Print the build's ID once it is queued instead of following its log." };
        var deploy = new Command("deploy",
            "Build and deploy a linked function now from the head of its branch. Exit 0 when its deployment is active, 1 otherwise.")
        {
            deployName, noWait,
        };
        deploy.SetAction(Cli.Action(host, (context, parse, ct) => DeployAsync(context, parse.GetValue(deployName)!, parse.GetValue(noWait), ct)));

        return new Command("github", "Where a function deploys from on GitHub: show, link, unlink and deploy now.") { show, link, unlink, deploy };
    }

    private static Argument<string> Name() => new("name") { Description = "The function's name." };

    private static string LinkPath(string name) => $"{FunctionCommands.FunctionPath(name)}/github";

    private static async Task ShowAsync(CliContext context, string name, CancellationToken cancellationToken)
    {
        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        GitHubLinkBody? link = null;
        await DbCommands.InProjectAsync(project, async () =>
            link = await api.GetAsync(LinkPath(name), CliJsonContext.Default.GitHubLinkBody, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false))
            .ConfigureAwait(false);

        context.Output.Result(new GitHubLinkResult(null, project, name, link), CliJsonContext.Default.GitHubLinkResult, output => Describe(output, name, link!));
    }

    private static async Task LinkAsync(CliContext context, string name, string repository, string branch, string? folder, CancellationToken cancellationToken)
    {
        var request = new SetGitHubLinkRequest(repository, branch, folder);
        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        GitHubLinkBody? link = null;
        await DbCommands.InProjectAsync(project, async () =>
        {
            link = context.DryRun
                ? await api.DryRunAsync(HttpMethod.Post, LinkPath(name), request, CliJsonContext.Default.SetGitHubLinkRequest, CliJsonContext.Default.GitHubLinkBody,
                    DbCommands.InProject(project), cancellationToken).ConfigureAwait(false)
                : await api.PostAsync(LinkPath(name), request, CliJsonContext.Default.SetGitHubLinkRequest, CliJsonContext.Default.GitHubLinkBody,
                    DbCommands.InProject(project), cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

        context.Output.Result(new GitHubLinkResult(context.DryRun ? true : null, project, name, link), CliJsonContext.Default.GitHubLinkResult, output =>
        {
            if (context.DryRun || link is null)
            {
                output.WriteLine($"Dry run: the server would link {name} to {repository} on {branch}. Nothing was linked.");
                return;
            }

            output.WriteLine($"Linked {name} to {link.Repository} on {link.Branch}, folder {Folder(link.Folder)}. The next push to {link.Branch} that changes the folder deploys it.");
            output.WriteLine($"Deploy it now with: orvano functions github deploy {name}");
        });
    }

    private static async Task UnlinkAsync(CliContext context, string name, CancellationToken cancellationToken)
    {
        if (context.ResolveCredential(context.ResolveInstance()).IsAgent)
        {
            throw CliErrors.AgentTokenNotAllowed("functions github unlink");
        }

        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        await DbCommands.InProjectAsync(project, () =>
            api.DeleteAsync(LinkPath(name), DbCommands.InProject(project) with { DryRun = context.DryRun }, cancellationToken)).ConfigureAwait(false);

        context.Output.Result(new GitHubUnlinkResult(context.DryRun ? true : null, project, name, !context.DryRun), CliJsonContext.Default.GitHubUnlinkResult,
            output => output.WriteLine(context.DryRun
                ? $"Dry run: the server would remove the GitHub link of {name}. Nothing was changed."
                : $"Removed the GitHub link of {name}. Pushes no longer deploy it."));
    }

    private static async Task DeployAsync(CliContext context, string name, bool noWait, CancellationToken cancellationToken)
    {
        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var path = $"{LinkPath(name)}/deploy";
        var options = DbCommands.InProject(project) with { Timeout = FunctionCommands.UploadTimeout };
        BuildBody? build = null;
        await DbCommands.InProjectAsync(project, async () =>
        {
            build = context.DryRun
                ? await api.DryRunAsync<object, BuildBody>(HttpMethod.Post, path, null, null, CliJsonContext.Default.BuildBody, options, cancellationToken).ConfigureAwait(false)
                : await api.CallAsync<object, BuildBody>(HttpMethod.Post, path, null, null, CliJsonContext.Default.BuildBody, options, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (context.DryRun || noWait)
        {
            Report(context, project, name, build, null);
            return;
        }

        var final = await FunctionCommands.FollowBuildAsync(context, api, project, name, build, cancellationToken).ConfigureAwait(false);
        DeploymentBody? deployment = null;
        if (final.DeploymentId is { } id)
        {
            deployment = await api.GetAsync($"{FunctionCommands.DeploymentsPath(name)}/{Uri.EscapeDataString(id)}", CliJsonContext.Default.DeploymentBody, cancellationToken,
                DbCommands.InProject(project)).ConfigureAwait(false);
        }

        Report(context, project, name, final, deployment);
        if (final.Status != "succeeded")
        {
            throw CliErrors.BuildFailed(final.Id, final.Status, final.Failure?.Reason, final.Failure?.ExitCode);
        }

        if (deployment is not { Active: true })
        {
            throw CliErrors.DeployNotActive(final.Id, deployment?.Id);
        }
    }

    private static void Report(CliContext context, ProjectRef project, string name, BuildBody? build, DeploymentBody? deployment)
    {
        context.Output.Result(new GitHubDeployResult(context.DryRun ? true : null, project, name, build, deployment), CliJsonContext.Default.GitHubDeployResult, output =>
        {
            var from = build?.Git is { } git ? $" from {git.Repository} {git.Branch} at {git.Commit[..7]}" : "";
            if (context.DryRun)
            {
                output.WriteLine($"Dry run: the server would build and deploy {name}{from}. Nothing was built.");
            }
            else if (build is null)
            {
                output.WriteLine("The server answered no build.");
            }
            else if (build.Status is "queued" or "building")
            {
                output.WriteLine(build.Id);
            }
            else if (deployment is { Active: true })
            {
                output.WriteLine($"Deployed {name}{from}: build {build.Id}, deployment {deployment.Id} is active.");
            }
            else
            {
                output.WriteLine($"Build {build.Id}{from} {build.Status}.");
            }
        });
    }

    private static void Describe(TextWriter output, string name, GitHubLinkBody link)
    {
        output.WriteLine($"{name} deploys from {link.Repository} on {link.Branch}, folder {Folder(link.Folder)}.");
        output.WriteLine(link.LastBuild is { } last
            ? $"Newest build from GitHub: {last.Id} {last.Status}{(last.GitCommit is { } c ? $" at {c[..Math.Min(7, c.Length)]}" : "")}, "
                + $"{last.CreatedAt.ToString("u", CultureInfo.InvariantCulture)}."
            : "No build from GitHub yet.");
    }

    private static string Folder(string folder) => folder.Length == 0 ? "the repository's root" : folder;
}
