using System.CommandLine;
using System.Globalization;
using System.Net.Http.Headers;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;
using Orvano.Cli.Core.Operations;

namespace Orvano.Cli.Commands.Functions;

/// <summary>
/// <c>orvano functions create|list|delete|build</c> and <c>orvano functions builds list|logs|cancel</c> (spec 0055,
/// AC-15), and <c>update</c>, <c>deploy</c>, <c>deployments list|activate|delete</c> and <c>rollback</c> (spec 0060,
/// AC-14), and <c>invoke</c> and <c>runs list|get</c> (spec 0062, in <see cref="FunctionCallCommands"/>), and <c>triggers list|add|remove</c> (spec 0064, in <see cref="TriggerCommands"/>), and <c>github show|link|unlink|deploy</c> (spec 0066, in <see cref="GitHubCommands"/>): the functions of the project in use, their builds, build logs, deployments and runs. The server decides who may do
/// what; an agent token runs every command but the two deletes.
/// </summary>
internal static class FunctionCommands
{
    private const string Path = "/v1/functions";

    /// <summary>An upload may take a while on a slow link; the server answers as soon as the source is stored.</summary>
    internal static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(10);

    /// <summary>A log read waits up to 25 seconds on the server, so it gets more than the default 30.</summary>
    private static readonly TimeSpan LogTimeout = TimeSpan.FromSeconds(60);

    private const int LogWaitSeconds = 25;

    private static Argument<string> Name() => new("name") { Description = "The function's name: lowercase letters, digits and hyphens." };

    private static Argument<string> BuildArgument() => new("build") { Description = "The build's ID (bld_...)." };

    private static Argument<string> DeploymentArgument() => new("deployment") { Description = "The deployment's ID (dpl_...)." };

    private static Option<string?> DirOption(string description) => new("--dir") { Description = description };

    public static Command Create(CliHost host)
    {
        var createName = Name();
        var createRuntime = new Option<string>("--runtime") { Description = "The runtime: node22, dart3 or dotnet10.", Required = true };
        var createDir = DirOption("Where to write the starter: an empty or new folder. Default ./<name>.");
        var noTemplate = new Option<bool>("--no-template") { Description = "Create the function on the server only and write no files." };
        var create = new Command("create", "Create a function and write its runtime's starter into a folder.") { createName, createRuntime, createDir, noTemplate };
        create.SetAction(Cli.Action(host, (context, parse, ct) => CreateAsync(context, parse.GetValue(createName)!, parse.GetValue(createRuntime)!,
            parse.GetValue(createDir), parse.GetValue(noTemplate), ct)));

        var list = new Command("list", "List the project's functions with their latest build.");
        list.SetAction(Cli.Action(host, ListAsync));

        var deleteName = Name();
        var deleteReason = new Option<string?>("--reason") { Description = "Why, for the person who approves it when an agent token runs this (at most 500 characters)." };
        var delete = new Command("delete", "Delete a function with every build, log and image it has. A running build stops. An agent token asks a person to approve it.")
        {
            deleteName, deleteReason,
        };
        delete.SetAction(Cli.Action(host, (context, parse, ct) => DeleteAsync(context, parse.GetValue(deleteName)!, parse.GetValue(deleteReason), ct)));

        var buildName = Name();
        var buildDir = DirOption("The function's folder. Default ./<name>.");
        var noWait = new Option<bool>("--no-wait") { Description = "Print the build's ID once it is queued instead of following its log." };
        var build = new Command("build", "Zip the function's folder, upload it and follow the build's log. Exit 0 when it succeeds, 1 when it fails or is canceled.")
        {
            buildName, buildDir, noWait,
        };
        build.SetAction(Cli.Action(host, (context, parse, ct) => BuildAsync(context, parse.GetValue(buildName)!, parse.GetValue(buildDir), parse.GetValue(noWait), ct)));

        var buildsListName = Name();
        var buildsList = new Command("list", "List a function's builds, newest first.") { buildsListName };
        buildsList.SetAction(Cli.Action(host, (context, parse, ct) => BuildsListAsync(context, parse.GetValue(buildsListName)!, ct)));

        var logsName = Name();
        var logsBuild = BuildArgument();
        var follow = new Option<bool>("--follow") { Description = "Keep printing new lines until the build ends." };
        var logs = new Command("logs", "Print a build's log.") { logsName, logsBuild, follow };
        logs.SetAction(Cli.Action(host, (context, parse, ct) => LogsAsync(context, parse.GetValue(logsName)!, parse.GetValue(logsBuild)!, parse.GetValue(follow), ct)));

        var cancelName = Name();
        var cancelBuild = BuildArgument();
        var cancel = new Command("cancel", "Cancel a queued or running build.") { cancelName, cancelBuild };
        cancel.SetAction(Cli.Action(host, (context, parse, ct) => CancelAsync(context, parse.GetValue(cancelName)!, parse.GetValue(cancelBuild)!, ct)));

        var builds = new Command("builds", "A function's builds and their logs.") { buildsList, logs, cancel };

        var updateName = Name();
        var updateRuntime = new Option<string?>("--runtime") { Description = "The runtime the next build uses: node22, dart3 or dotnet10." };
        var updateTimeout = new Option<int?>("--timeout") { Description = "Seconds a call may run before it ends timeout: 1 to 300 (the instance may allow less)." };
        var updateMemory = new Option<int?>("--memory") { Description = "Megabytes of memory per call: 128 to 1024 (the instance may allow less)." };
        var updateConcurrency = new Option<int?>("--concurrency") { Description = "Calls that may run at once: 1 to 10 (the instance may allow less)." };
        var update = new Command("update", "Change a function's runtime or run limits.") { updateName, updateRuntime, updateTimeout, updateMemory, updateConcurrency };
        update.SetAction(Cli.Action(host, (context, parse, ct) => UpdateAsync(context, parse.GetValue(updateName)!, parse.GetValue(updateRuntime),
            parse.GetValue(updateTimeout), parse.GetValue(updateMemory), parse.GetValue(updateConcurrency), ct)));

        var deployName = Name();
        var deployDir = DirOption("The function's folder. Default ./<name>.");
        var deployNoWait = new Option<bool>("--no-wait") { Description = "Print the build's ID once it is queued instead of following its log." };
        var deploy = new Command("deploy",
            "Zip the function's folder, build it and make it live when the build succeeds. Exit 0 when its deployment is active, 1 otherwise.")
        {
            deployName, deployDir, deployNoWait,
        };
        deploy.SetAction(Cli.Action(host, (context, parse, ct) => DeployAsync(context, parse.GetValue(deployName)!, parse.GetValue(deployDir),
            parse.GetValue(deployNoWait), ct)));

        var deploymentsListName = Name();
        var deploymentsList = new Command("list", "List a function's deployments, newest first.") { deploymentsListName };
        deploymentsList.SetAction(Cli.Action(host, (context, parse, ct) => DeploymentsListAsync(context, parse.GetValue(deploymentsListName)!, ct)));

        var activateName = Name();
        var activateDeployment = DeploymentArgument();
        var activate = new Command("activate", "Make a deployment the function's active one: its next call runs it, with no rebuild.") { activateName, activateDeployment };
        activate.SetAction(Cli.Action(host, (context, parse, ct) => ActivateAsync(context, parse.GetValue(activateName)!, parse.GetValue(activateDeployment)!, ct)));

        var deploymentDeleteName = Name();
        var deploymentDeleteId = DeploymentArgument();
        var deploymentDelete = new Command("delete", "Delete an inactive deployment with its build, log and image.") { deploymentDeleteName, deploymentDeleteId };
        deploymentDelete.SetAction(Cli.Action(host, (context, parse, ct) => DeploymentDeleteAsync(context, parse.GetValue(deploymentDeleteName)!,
            parse.GetValue(deploymentDeleteId)!, ct)));

        var deployments = new Command("deployments", "A function's deployments: list, activate and delete them.") { deploymentsList, activate, deploymentDelete };

        var rollbackName = Name();
        var rollback = new Command("rollback", "Activate the newest deployment made before the active one.") { rollbackName };
        rollback.SetAction(Cli.Action(host, (context, parse, ct) => RollbackAsync(context, parse.GetValue(rollbackName)!, ct)));

        return new Command("functions", "Functions of the project in use: create, build, deploy and delete them.")
        {
            create, list, update, delete, build, deploy, builds, deployments, rollback, FunctionCallCommands.Invoke(host), FunctionCallCommands.Runs(host), TriggerCommands.Create(host), GitHubCommands.Create(host),
        };
    }

    internal sealed record Session(ApiClient Api, ProjectRef Project);

    internal static async Task<Session> StartAsync(CliContext context, CancellationToken cancellationToken)
    {
        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        var api = context.Api(instance, credential);
        try
        {
            var project = await context.ResolveProjectAsync(api, instance, cancellationToken, credential).ConfigureAwait(false);
            return new Session(api, project);
        }
        catch
        {
            api.Dispose();
            throw;
        }
    }

    internal static string FunctionPath(string name) => $"{Path}/{Uri.EscapeDataString(name)}";

    private static string BuildPath(string name, string build) => $"{FunctionPath(name)}/builds/{Uri.EscapeDataString(build)}";

    private static string Resolve(CliContext context, string? dir, string name) =>
        System.IO.Path.GetFullPath(dir ?? name, context.Host.WorkingDirectory);

    // ---- functions create ------------------------------------------------------------------------------------------

    private static async Task CreateAsync(CliContext context, string name, string runtime, string? dir, bool noTemplate, CancellationToken cancellationToken)
    {
        var folder = noTemplate ? null : Resolve(context, dir, name);
        if (folder is not null && Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
        {
            throw CliErrors.InputInvalid($"{folder} is not empty.", "Pass --dir with an empty or new folder, or --no-template to write no files.");
        }

        if (folder is not null && File.Exists(folder))
        {
            throw CliErrors.InputInvalid($"{folder} is a file.", "Pass --dir with an empty or new folder.");
        }

        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var request = new CreateFunctionRequest(name, runtime);
        FunctionBody? function = null;
        await DbCommands.InProjectAsync(project, async () =>
        {
            function = context.DryRun
                ? await api.DryRunAsync(HttpMethod.Post, Path, request, CliJsonContext.Default.CreateFunctionRequest, CliJsonContext.Default.FunctionBody,
                    DbCommands.InProject(project), cancellationToken).ConfigureAwait(false)
                : await api.PostAsync(Path, request, CliJsonContext.Default.CreateFunctionRequest, CliJsonContext.Default.FunctionBody,
                    DbCommands.InProject(project), cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (function is null)
        {
            throw CliErrors.Unexpected("The server answered no function.");
        }

        var template = folder is null ? [] : Templates.For(function.Runtime);
        if (folder is not null && template.Count == 0)
        {
            context.Output.Notice($"This CLI has no starter for {function.Runtime}, so no files were written.");
        }

        if (!context.DryRun && folder is not null)
        {
            foreach (var (relative, bytes) in template)
            {
                var target = System.IO.Path.Combine(folder, relative);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                await using var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
                await file.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }
        }

        var files = template.Select(t => t.Path).ToList();
        var result = new FunctionResult(context.DryRun ? true : null, project, function, folder is null || template.Count == 0 ? null : folder, files);
        context.Output.Result(result, CliJsonContext.Default.FunctionResult, output =>
        {
            if (context.DryRun)
            {
                output.WriteLine($"Dry run: the server would create the {function.Runtime} function {function.Name}"
                    + (result.Folder is null ? "." : $", and {files.Count} starter files would go into {result.Folder}.") + " Nothing was changed.");
                return;
            }

            output.WriteLine($"Created the {function.Runtime} function {function.Name} ({function.Id}).");
            if (result.Folder is not null)
            {
                output.WriteLine($"Wrote {string.Join(", ", files)} into {result.Folder}.");
                output.WriteLine($"Build it with: orvano functions build {function.Name}{(Resolve(context, null, name) == result.Folder ? "" : $" --dir {result.Folder}")}");
            }
        });
    }

    // ---- functions list --------------------------------------------------------------------------------------------

    private static async Task ListAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var all = new List<FunctionBody>();
        await DbCommands.InProjectAsync(project, async () =>
        {
            string? cursor = null;
            do
            {
                var page = await api.GetAsync($"{Path}?limit=200{Cursor(cursor)}", CliJsonContext.Default.FunctionPage, cancellationToken, DbCommands.InProject(project))
                    .ConfigureAwait(false);
                all.AddRange(page.Data);
                cursor = page.NextCursor;
            }
            while (cursor is not null);
        }).ConfigureAwait(false);

        context.Output.Result(new FunctionListResult(project, all), CliJsonContext.Default.FunctionListResult, output =>
        {
            if (all.Count == 0)
            {
                output.WriteLine($"No functions in {project.Name ?? project.Id}. Create one with orvano functions create <name> --runtime node22.");
                return;
            }

            output.WriteLine("NAME\tRUNTIME\tLATEST BUILD\tSTATUS");
            foreach (var function in all)
            {
                output.WriteLine(string.Join('\t', function.Name, function.Runtime, function.LatestBuild?.Id ?? "-", function.LatestBuild?.Status ?? "-"));
            }
        });
    }

    // ---- functions delete ------------------------------------------------------------------------------------------

    private static async Task DeleteAsync(CliContext context, string name, string? reason, CancellationToken cancellationToken)
    {
        if (reason is { Length: > OperationCommand.MaxReasonLength })
        {
            throw CliErrors.Usage($"--reason is {reason.Length} characters; the most is {OperationCommand.MaxReasonLength}.");
        }

        var agent = context.ResolveCredential(context.ResolveInstance()).IsAgent;
        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;

        var project = session.Project;
        if (agent)
        {
            // Spec 0070, AC-12: an agent's delete waits in the approval queue (function.request_delete, spec 0067).
            var request = new DeleteApprovalRequestBody(reason);
            if (context.DryRun)
            {
                await DbCommands.InProjectAsync(project, () =>
                    api.DryRunAsync(HttpMethod.Post, $"{FunctionPath(name)}/request_delete", request, CliJsonContext.Default.DeleteApprovalRequestBody,
                        CliJsonContext.Default.DeleteRequestAnswerBody, DbCommands.InProject(project), cancellationToken)).ConfigureAwait(false);
                context.Output.Result(new FunctionDeleteResult(true, project, name, false), CliJsonContext.Default.FunctionDeleteResult, output =>
                    output.WriteLine($"Dry run: the server would ask a person to approve deleting the function {name}. Nothing was asked."));
                return;
            }

            DeleteRequestAnswerBody? answer = null;
            await DbCommands.InProjectAsync(project, async () =>
                answer = await api.PostAsync($"{FunctionPath(name)}/request_delete", request, CliJsonContext.Default.DeleteApprovalRequestBody,
                    CliJsonContext.Default.DeleteRequestAnswerBody, DbCommands.InProject(project), cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
            throw CliErrors.ApprovalRequested($"Deleting the function {name}", answer!.PendingApproval);
        }

        await DbCommands.InProjectAsync(project, () =>
            api.DeleteAsync(FunctionPath(name), DbCommands.InProject(project) with { DryRun = context.DryRun }, cancellationToken)).ConfigureAwait(false);

        var result = new FunctionDeleteResult(context.DryRun ? true : null, project, name, !context.DryRun);
        context.Output.Result(result, CliJsonContext.Default.FunctionDeleteResult, output => output.WriteLine(context.DryRun
            ? $"Dry run: the server would delete the function {name} with its builds, logs and images. Nothing was deleted."
            : $"Deleted the function {name}."));
    }

    // ---- functions build -------------------------------------------------------------------------------------------

    private static async Task BuildAsync(CliContext context, string name, string? dir, bool noWait, CancellationToken cancellationToken)
    {
        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var (build, source) = await UploadAsync(context, api, project, name, dir, deploy: false, cancellationToken).ConfigureAwait(false);
        using var _ = source;
        if (context.DryRun || noWait)
        {
            ReportBuild(context, project, build, source);
            return;
        }

        var final = await FollowBuildAsync(context, api, project, name, build, cancellationToken).ConfigureAwait(false);
        ReportBuild(context, project, final, source);
        if (final.Status != "succeeded")
        {
            throw CliErrors.BuildFailed(final.Id, final.Status, final.Failure?.Reason, final.Failure?.ExitCode);
        }
    }

    /// <summary>Packs the folder and uploads it as a new build, with <c>deploy=true</c> when deploying. The caller disposes the pack.</summary>
    private static async Task<(BuildBody? Build, PackedSource Source)> UploadAsync(CliContext context, ApiClient api, ProjectRef project, string name, string? dir,
        bool deploy, CancellationToken cancellationToken)
    {
        FunctionBody? function = null;
        await DbCommands.InProjectAsync(project, async () =>
            function = await api.GetAsync(FunctionPath(name), CliJsonContext.Default.FunctionBody, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false))
            .ConfigureAwait(false);

        var source = await SourceZip.PackAsync(Resolve(context, dir, name), function!.Runtime, cancellationToken).ConfigureAwait(false);
        foreach (var link in source.Skipped)
        {
            context.Output.Notice($"Skipped {link}: symbolic links and special files are not uploaded.");
        }

        HttpContent Content()
        {
            var file = new StreamContent(new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read));
            file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            return new MultipartFormDataContent { { file, "source", "source.zip" } };
        }

        var path = $"{FunctionPath(name)}/builds{(deploy ? "?deploy=true" : "")}";
        var options = DbCommands.InProject(project) with { Timeout = UploadTimeout };
        BuildBody? build = null;
        try
        {
            await DbCommands.InProjectAsync(project, async () =>
            {
                build = context.DryRun
                    ? await api.DryRunContentAsync(HttpMethod.Post, path, Content, CliJsonContext.Default.BuildBody, options, cancellationToken).ConfigureAwait(false)
                    : await api.SendContentAsync(HttpMethod.Post, path, Content, CliJsonContext.Default.BuildBody, options, cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch
        {
            source.Dispose();
            throw;
        }

        return (build, source);
    }

    /// <summary>Follows a queued build's log to its end and answers the build as it ended.</summary>
    internal static async Task<BuildBody> FollowBuildAsync(CliContext context, ApiClient api, ProjectRef project, string name, BuildBody? build,
        CancellationToken cancellationToken)
    {
        if (build is null)
        {
            throw CliErrors.Unexpected("The server answered no build.");
        }

        context.Output.Notice($"Building {name} ({build.Id}) on {build.Runtime}.");
        await FollowAsync(api, project, name, build.Id, follow: true, line => context.Output.Notice(Show(line)), cancellationToken).ConfigureAwait(false);
        return await api.GetAsync(BuildPath(name, build.Id), CliJsonContext.Default.BuildBody, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false);
    }

    private static void ReportBuild(CliContext context, ProjectRef project, BuildBody? build, PackedSource source)
    {
        var result = new BuildResult(context.DryRun ? true : null, project, build, source.Files, source.Skipped, source.Bytes);
        context.Output.Result(result, CliJsonContext.Default.BuildResult, output =>
        {
            if (context.DryRun)
            {
                output.WriteLine($"Dry run: the server would build {source.Files.Count} files ({Size(source.Bytes)} zipped). Nothing was built.");
            }
            else if (build is null)
            {
                output.WriteLine("The server answered no build.");
            }
            else if (build.Status is "queued" or "building")
            {
                output.WriteLine(build.Id);
            }
            else
            {
                output.WriteLine($"Build {build.Id} {build.Status}{(build.DurationMs is { } ms ? $" in {(ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)} s" : "")}.");
            }
        });
    }

    // ---- functions update ------------------------------------------------------------------------------------------

    private static async Task UpdateAsync(CliContext context, string name, string? runtime, int? timeoutSeconds, int? memoryMb, int? concurrency,
        CancellationToken cancellationToken)
    {
        if (runtime is null && timeoutSeconds is null && memoryMb is null && concurrency is null)
        {
            throw CliErrors.Usage("Nothing to change.", "Pass --runtime, --timeout, --memory or --concurrency.");
        }

        if (timeoutSeconds is < 1 or > 300)
        {
            throw CliErrors.InputInvalid("--timeout is from 1 to 300 seconds.", "Pass a whole number of seconds.");
        }

        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var request = new UpdateFunctionRequest(runtime, timeoutSeconds * 1000, memoryMb, concurrency);
        FunctionBody? function = null;
        await DbCommands.InProjectAsync(project, async () =>
        {
            function = context.DryRun
                ? await api.DryRunAsync(HttpMethod.Patch, FunctionPath(name), request, CliJsonContext.Default.UpdateFunctionRequest, CliJsonContext.Default.FunctionBody,
                    DbCommands.InProject(project), cancellationToken).ConfigureAwait(false)
                : await api.CallAsync(HttpMethod.Patch, FunctionPath(name), request, CliJsonContext.Default.UpdateFunctionRequest, CliJsonContext.Default.FunctionBody,
                    DbCommands.InProject(project), cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

        context.Output.Result(new FunctionUpdateResult(context.DryRun ? true : null, project, function), CliJsonContext.Default.FunctionUpdateResult, output =>
        {
            if (context.DryRun || function is null)
            {
                output.WriteLine($"Dry run: the server would update the function {name}. Nothing was changed.");
                return;
            }

            output.WriteLine($"Updated {function.Name}: {function.Runtime}, timeout {function.TimeoutMs / 1000.0:0.###} s, {function.MemoryMb} MB, "
                + $"concurrency {function.Concurrency}.");
        });
    }

    // ---- functions deploy ------------------------------------------------------------------------------------------

    private static async Task DeployAsync(CliContext context, string name, string? dir, bool noWait, CancellationToken cancellationToken)
    {
        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var (build, source) = await UploadAsync(context, api, project, name, dir, deploy: true, cancellationToken).ConfigureAwait(false);
        using var _ = source;
        if (context.DryRun || noWait)
        {
            ReportDeploy(context, project, build, null, source);
            return;
        }

        var (final, deployment) = await FollowDeployAsync(context, api, project, name, build, cancellationToken).ConfigureAwait(false);
        ReportDeploy(context, project, final, deployment, source);
        CheckDeployed(final, deployment);
    }

    // Follows the build to its end and reads the deployment it made, if any.
    private static async Task<(BuildBody Build, DeploymentBody? Deployment)> FollowDeployAsync(CliContext context, ApiClient api, ProjectRef project, string name,
        BuildBody? build, CancellationToken cancellationToken)
    {
        var final = await FollowBuildAsync(context, api, project, name, build, cancellationToken).ConfigureAwait(false);
        var deployment = final.DeploymentId is { } id
            ? await api.GetAsync($"{DeploymentsPath(name)}/{Uri.EscapeDataString(id)}", CliJsonContext.Default.DeploymentBody, cancellationToken,
                DbCommands.InProject(project)).ConfigureAwait(false)
            : null;
        return (final, deployment);
    }

    private static void CheckDeployed(BuildBody final, DeploymentBody? deployment)
    {
        if (final.Status != "succeeded")
        {
            throw CliErrors.BuildFailed(final.Id, final.Status, final.Failure?.Reason, final.Failure?.ExitCode);
        }

        if (deployment is not { Active: true })
        {
            throw CliErrors.DeployNotActive(final.Id, deployment?.Id);
        }
    }

    /// <summary>
    /// Spec 0075, AC-20: packs a folder, uploads it as a build with <c>deploy=true</c> and follows its log to its end, as
    /// <c>orvano functions deploy</c> does. Throws <c>cli.build_failed</c> or <c>cli.deploy_not_active</c>.
    /// </summary>
    internal static async Task DeployFolderAsync(CliContext context, ApiClient api, ProjectRef project, string name, string folder,
        CancellationToken cancellationToken)
    {
        var (build, source) = await UploadAsync(context, api, project, name, folder, deploy: true, cancellationToken).ConfigureAwait(false);
        using var _ = source;
        var (final, deployment) = await FollowDeployAsync(context, api, project, name, build, cancellationToken).ConfigureAwait(false);
        CheckDeployed(final, deployment);
    }

    private static void ReportDeploy(CliContext context, ProjectRef project, BuildBody? build, DeploymentBody? deployment, PackedSource source)
    {
        var result = new DeployResult(context.DryRun ? true : null, project, build, deployment, source.Files, source.Skipped, source.Bytes);
        context.Output.Result(result, CliJsonContext.Default.DeployResult, output =>
        {
            if (context.DryRun)
            {
                output.WriteLine($"Dry run: the server would build and deploy {source.Files.Count} files ({Size(source.Bytes)} zipped). Nothing was built.");
            }
            else if (build is null)
            {
                output.WriteLine("The server answered no build.");
            }
            else if (build.Status is "queued" or "building")
            {
                output.WriteLine(build.Id);
            }
            else if (deployment is not null)
            {
                output.WriteLine($"Build {build.Id} {build.Status}; deployment {deployment.Id} is {(deployment.Active ? "active" : "not active")}.");
            }
            else
            {
                output.WriteLine($"Build {build.Id} {build.Status}.");
            }
        });
    }

    // ---- functions deployments -------------------------------------------------------------------------------------

    internal static string DeploymentsPath(string name) => $"{FunctionPath(name)}/deployments";

    private static async Task<List<DeploymentBody>> AllDeploymentsAsync(ApiClient api, ProjectRef project, string name, CancellationToken cancellationToken)
    {
        var all = new List<DeploymentBody>();
        await DbCommands.InProjectAsync(project, async () =>
        {
            string? cursor = null;
            do
            {
                var page = await api.GetAsync($"{DeploymentsPath(name)}?limit=200{Cursor(cursor)}", CliJsonContext.Default.DeploymentPage, cancellationToken,
                    DbCommands.InProject(project)).ConfigureAwait(false);
                all.AddRange(page.Data);
                cursor = page.NextCursor;
            }
            while (cursor is not null);
        }).ConfigureAwait(false);
        return all;
    }

    private static async Task DeploymentsListAsync(CliContext context, string name, CancellationToken cancellationToken)
    {
        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var all = await AllDeploymentsAsync(api, project, name, cancellationToken).ConfigureAwait(false);
        context.Output.Result(new DeploymentListResult(project, name, all), CliJsonContext.Default.DeploymentListResult, output =>
        {
            if (all.Count == 0)
            {
                output.WriteLine($"{name} has no deployments. Make one with orvano functions deploy {name}.");
                return;
            }

            output.WriteLine("DEPLOYMENT	ACTIVE	BUILD	RUNTIME	CREATED");
            foreach (var deployment in all)
            {
                output.WriteLine(string.Join('\t', deployment.Id, deployment.Active ? "yes" : "-", deployment.BuildId, deployment.Runtime,
                    deployment.CreatedAt.ToString("u", CultureInfo.InvariantCulture)));
            }
        });
    }

    private static async Task ActivateAsync(CliContext context, string name, string deployment, CancellationToken cancellationToken)
    {
        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var active = await ActivateOnServerAsync(context, api, project, name, deployment, cancellationToken).ConfigureAwait(false);
        ReportActivated(context, project, name, deployment, active, rollback: false);
    }

    private static async Task<DeploymentBody?> ActivateOnServerAsync(CliContext context, ApiClient api, ProjectRef project, string name, string deployment,
        CancellationToken cancellationToken)
    {
        var path = $"{DeploymentsPath(name)}/{Uri.EscapeDataString(deployment)}/activate";
        DeploymentBody? active = null;
        await DbCommands.InProjectAsync(project, async () =>
        {
            active = context.DryRun
                ? await api.DryRunAsync<object, DeploymentBody>(HttpMethod.Post, path, null, null, CliJsonContext.Default.DeploymentBody, DbCommands.InProject(project),
                    cancellationToken).ConfigureAwait(false)
                : await api.CallAsync<object, DeploymentBody>(HttpMethod.Post, path, null, null, CliJsonContext.Default.DeploymentBody, DbCommands.InProject(project),
                    cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return active;
    }

    private static void ReportActivated(CliContext context, ProjectRef project, string name, string deployment, DeploymentBody? active, bool rollback) =>
        context.Output.Result(new DeploymentResult(context.DryRun ? true : null, project, name, active), CliJsonContext.Default.DeploymentResult, output =>
            output.WriteLine(context.DryRun
                ? $"Dry run: the server would make {deployment} the active deployment of {name}. Nothing was changed."
                : $"{(rollback ? "Rolled back" : "Activated")}: {name} now runs {deployment} (build {active?.BuildId})."));

    private static async Task DeploymentDeleteAsync(CliContext context, string name, string deployment, CancellationToken cancellationToken)
    {
        if (context.ResolveCredential(context.ResolveInstance()).IsAgent)
        {
            throw CliErrors.AgentTokenNotAllowed("functions deployments delete");
        }

        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        await DbCommands.InProjectAsync(project, () => api.DeleteAsync($"{DeploymentsPath(name)}/{Uri.EscapeDataString(deployment)}",
            DbCommands.InProject(project) with { DryRun = context.DryRun }, cancellationToken)).ConfigureAwait(false);
        context.Output.Result(new DeploymentDeleteResult(context.DryRun ? true : null, project, name, deployment, !context.DryRun),
            CliJsonContext.Default.DeploymentDeleteResult, output => output.WriteLine(context.DryRun
                ? $"Dry run: the server would delete the deployment {deployment} with its build, log and image. Nothing was deleted."
                : $"Deleted the deployment {deployment}."));
    }

    private static async Task RollbackAsync(CliContext context, string name, CancellationToken cancellationToken)
    {
        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var all = await AllDeploymentsAsync(api, project, name, cancellationToken).ConfigureAwait(false);
        var active = all.FirstOrDefault(d => d.Active) ?? throw CliErrors.NothingToRollBack(name, noneActive: true);
        var target = RollbackTarget(all, active) ?? throw CliErrors.NothingToRollBack(name, noneActive: false);
        var activated = await ActivateOnServerAsync(context, api, project, name, target.Id, cancellationToken).ConfigureAwait(false);
        ReportActivated(context, project, name, target.Id, activated, rollback: true);
    }

    /// <summary>The newest deployment created before the active one: by <c>created_at</c>, then ID (spec 0060, "Value sourcing").</summary>
    internal static DeploymentBody? RollbackTarget(IReadOnlyList<DeploymentBody> all, DeploymentBody active) =>
        all.Where(d => d.CreatedAt < active.CreatedAt || (d.CreatedAt == active.CreatedAt && string.CompareOrdinal(d.Id, active.Id) < 0))
            .OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id, StringComparer.Ordinal).FirstOrDefault();

    // ---- functions builds ------------------------------------------------------------------------------------------

    private static async Task BuildsListAsync(CliContext context, string name, CancellationToken cancellationToken)
    {
        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var all = new List<BuildBody>();
        await DbCommands.InProjectAsync(project, async () =>
        {
            string? cursor = null;
            do
            {
                var page = await api.GetAsync($"{FunctionPath(name)}/builds?limit=200{Cursor(cursor)}", CliJsonContext.Default.BuildPage, cancellationToken,
                    DbCommands.InProject(project)).ConfigureAwait(false);
                all.AddRange(page.Data);
                cursor = page.NextCursor;
            }
            while (cursor is not null);
        }).ConfigureAwait(false);

        context.Output.Result(new BuildListResult(project, name, all), CliJsonContext.Default.BuildListResult, output =>
        {
            if (all.Count == 0)
            {
                output.WriteLine($"{name} has no builds. Start one with orvano functions build {name}.");
                return;
            }

            output.WriteLine("BUILD\tSTATUS\tRUNTIME\tCREATED\tFAILURE");
            foreach (var build in all)
            {
                output.WriteLine(string.Join('\t', build.Id, build.Status, build.Runtime, build.CreatedAt.ToString("u", CultureInfo.InvariantCulture),
                    build.Failure?.Reason ?? "-"));
            }
        });
    }

    private static async Task LogsAsync(CliContext context, string name, string build, bool follow, CancellationToken cancellationToken)
    {
        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        (List<BuildLogLine> Lines, bool Done, bool Truncated) log = ([], false, false);
        await DbCommands.InProjectAsync(project, async () =>
            log = await FollowAsync(api, project, name, build, follow, context.Output.Json ? null : line =>
            {
                context.Host.Out.WriteLine(Show(line));
                context.Host.Out.Flush();
            }, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

        context.Output.Result(new BuildLogsResult(project, build, log.Lines, log.Done, log.Truncated), CliJsonContext.Default.BuildLogsResult, output =>
        {
            if (log.Truncated)
            {
                output.WriteLine("The log was cut off at the server's line or byte limit.");
            }
        });
    }

    private static async Task CancelAsync(CliContext context, string name, string build, CancellationToken cancellationToken)
    {
        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var path = $"{BuildPath(name, build)}/cancel";
        BuildBody? canceled = null;
        await DbCommands.InProjectAsync(project, async () =>
        {
            canceled = context.DryRun
                ? await api.DryRunAsync<object, BuildBody>(HttpMethod.Post, path, null, null, CliJsonContext.Default.BuildBody, DbCommands.InProject(project), cancellationToken)
                    .ConfigureAwait(false)
                : await api.CallAsync<object, BuildBody>(HttpMethod.Post, path, null, null, CliJsonContext.Default.BuildBody, DbCommands.InProject(project), cancellationToken)
                    .ConfigureAwait(false);
        }).ConfigureAwait(false);

        context.Output.Result(new BuildCancelResult(context.DryRun ? true : null, project, canceled), CliJsonContext.Default.BuildCancelResult, output =>
            output.WriteLine(context.DryRun ? $"Dry run: the server would cancel the build {build}. Nothing was changed." : $"Canceled the build {build}."));
    }

    // ---- the log -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Reads a build's log from the start. With <paramref name="follow"/> it waits on the server for new lines until
    /// the log is done; without it, it reads the lines there are now and stops.
    /// </summary>
    private static async Task<(List<BuildLogLine> Lines, bool Done, bool Truncated)> FollowAsync(ApiClient api, ProjectRef project, string name, string build, bool follow,
        Action<BuildLogLine>? onLine, CancellationToken cancellationToken)
    {
        var lines = new List<BuildLogLine>();
        var after = 0;
        var truncated = false;
        var options = DbCommands.InProject(project) with { Timeout = LogTimeout };
        while (true)
        {
            var page = await api.GetAsync($"{BuildPath(name, build)}/logs?after={after}&limit=1000&wait={(follow ? LogWaitSeconds : 0)}",
                CliJsonContext.Default.BuildLogPage, cancellationToken, options).ConfigureAwait(false);
            foreach (var line in page.Lines)
            {
                lines.Add(line);
                onLine?.Invoke(line);
            }

            after = Math.Max(after, page.NextAfter);
            truncated |= page.Truncated;
            if (page.Done || (!follow && page.Lines.Count == 0))
            {
                return (lines, page.Done, truncated);
            }
        }
    }

    /// <summary>A build's log line as the terminal shows it.</summary>
    public static string Show(BuildLogLine line) => (line.Stream == "system" ? "orvano: " : "") + MigrationChanges.CleanLog(line.Text);

    private static string Cursor(string? cursor) => cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}";

    private static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => $"{(bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)} KiB",
        _ => $"{(bytes / 1024.0 / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)} MiB",
    };
}
