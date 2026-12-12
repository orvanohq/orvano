using System.CommandLine;
using System.Globalization;
using System.Net.Http.Headers;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Functions;

/// <summary>
/// <c>orvano functions create|list|delete|build</c> and <c>orvano functions builds list|logs|cancel</c> (spec 0055,
/// AC-15): the functions of the project in use, their builds and build logs. The server decides who may do what; an
/// agent token runs every command but <c>delete</c>.
/// </summary>
internal static class FunctionCommands
{
    private const string Path = "/v1/functions";

    /// <summary>An upload may take a while on a slow link; the server answers as soon as the source is stored.</summary>
    private static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(10);

    /// <summary>A log read waits up to 25 seconds on the server, so it gets more than the default 30.</summary>
    private static readonly TimeSpan LogTimeout = TimeSpan.FromSeconds(60);

    private const int LogWaitSeconds = 25;

    private static Argument<string> Name() => new("name") { Description = "The function's name: lowercase letters, digits and hyphens." };

    private static Argument<string> BuildArgument() => new("build") { Description = "The build's ID (bld_...)." };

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
        var delete = new Command("delete", "Delete a function with every build, log and image it has. A running build stops.") { deleteName };
        delete.SetAction(Cli.Action(host, (context, parse, ct) => DeleteAsync(context, parse.GetValue(deleteName)!, ct)));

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
        return new Command("functions", "Functions of the project in use: create, build and delete them.") { create, list, delete, build, builds };
    }

    private sealed record Session(ApiClient Api, ProjectRef Project);

    private static async Task<Session> StartAsync(CliContext context, CancellationToken cancellationToken)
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

    private static string FunctionPath(string name) => $"{Path}/{Uri.EscapeDataString(name)}";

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

    private static async Task DeleteAsync(CliContext context, string name, CancellationToken cancellationToken)
    {
        if (context.ResolveCredential(context.ResolveInstance()).IsAgent)
        {
            throw CliErrors.AgentTokenNotAllowed("functions delete");
        }

        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;

        var project = session.Project;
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
        FunctionBody? function = null;
        await DbCommands.InProjectAsync(project, async () =>
            function = await api.GetAsync(FunctionPath(name), CliJsonContext.Default.FunctionBody, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false))
            .ConfigureAwait(false);

        using var source = await SourceZip.PackAsync(Resolve(context, dir, name), function!.Runtime, cancellationToken).ConfigureAwait(false);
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

        var path = $"{FunctionPath(name)}/builds";
        var options = DbCommands.InProject(project) with { Timeout = UploadTimeout };
        BuildBody? build = null;
        await DbCommands.InProjectAsync(project, async () =>
        {
            build = context.DryRun
                ? await api.DryRunContentAsync(HttpMethod.Post, path, Content, CliJsonContext.Default.BuildBody, options, cancellationToken).ConfigureAwait(false)
                : await api.SendContentAsync(HttpMethod.Post, path, Content, CliJsonContext.Default.BuildBody, options, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (context.DryRun || noWait)
        {
            ReportBuild(context, project, build, source);
            return;
        }

        if (build is null)
        {
            throw CliErrors.Unexpected("The server answered no build.");
        }
        context.Output.Notice($"Building {name} ({build.Id}) on {build.Runtime}.");
        await FollowAsync(api, project, name, build.Id, follow: true, line => context.Output.Notice(Show(line)), cancellationToken).ConfigureAwait(false);
        var final = await api.GetAsync(BuildPath(name, build.Id), CliJsonContext.Default.BuildBody, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false);
        ReportBuild(context, project, final, source);
        if (final.Status != "succeeded")
        {
            throw CliErrors.BuildFailed(final.Id, final.Status, final.Failure?.Reason, final.Failure?.ExitCode);
        }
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

    private static string Show(BuildLogLine line) => line.Stream == "system" ? $"orvano: {line.Text}" : line.Text;

    private static string Cursor(string? cursor) => cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}";

    private static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => $"{(bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)} KiB",
        _ => $"{(bytes / 1024.0 / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)} MiB",
    };
}
