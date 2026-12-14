using System.CommandLine;
using System.Globalization;
using System.Net.Http.Headers;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Commands.Functions;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Sites;

/// <summary>
/// <c>orvano sites deploy</c> (spec 0076, AC-15): zips a built folder and uploads it as a new deployment of a site,
/// with <c>--prod</c> to promote it and <c>--spa</c> or <c>--fallback</c> for a single page app. On a <c>nextjs</c> site
/// (spec 0082, AC-16) it zips the app's source instead, follows the build log and exits by the build's result. Every
/// other <c>orvano sites</c> command is generated from the contract (<c>cli/commands.yaml</c>).
/// </summary>
internal static class SiteCommands
{
    /// <summary>A site upload may take a while on a slow link; the server answers once the files are stored.</summary>
    private static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(10);

    /// <summary>The folders left out at any depth: point the command at the build output, not the project.</summary>
    internal static readonly IReadOnlyList<string> ExcludedFolders = [".git", ".orvano", "node_modules"];

    /// <summary>The files left out at any depth.</summary>
    internal static readonly IReadOnlyList<string> ExcludedFiles = [".DS_Store"];

    /// <summary>The folders a Next.js source leaves out at any depth (spec 0082, AC-16).</summary>
    internal static readonly IReadOnlyList<string> NextExcludedFolders = [".git", ".orvano", "node_modules", ".next"];

    /// <summary>How long one log read may take: the server waits up to <see cref="LogWaitSeconds"/> for new lines.</summary>
    private static readonly TimeSpan LogTimeout = TimeSpan.FromSeconds(60);

    private const int LogWaitSeconds = 20;

    /// <summary>Whether a Next.js source leaves a file out: <c>.env*.local</c> holds a developer's own values.</summary>
    internal static bool IsLocalEnv(string name) => name.StartsWith(".env", StringComparison.Ordinal) && name.EndsWith(".local", StringComparison.Ordinal);

    public static Command Create(CliHost host)
    {
        var dir = new Argument<string?>("dir") { Description = "The built folder to upload. Default the current folder.", Arity = ArgumentArity.ZeroOrOne };
        var site = new Option<string>("--site") { Description = "The site's name.", Required = true };
        var prod = new Option<bool>("--prod") { Description = "Serve the new deployment on the site's production address at once." };
        var fallback = new Option<string?>("--fallback") { Description = "The file to serve, with status 200, for a route with no file (such as index.html for a single page app)." };
        var spa = new Option<bool>("--spa") { Description = "The same as --fallback index.html." };
        var noWait = new Option<bool>("--no-wait") { Description = "On a Next.js site, exit once the source is uploaded instead of following the build." };
        var deploy = new Command("deploy",
            "Zip a built folder (or, on a Next.js site, the app's source) and upload it as a new deployment of a site. Prints its ID and preview address.")
        {
            dir, site, prod, fallback, spa, noWait,
        };
        deploy.SetAction(Cli.Action(host, (context, parse, ct) => DeployAsync(context, parse.GetValue(dir), parse.GetValue(site)!, parse.GetValue(prod),
            parse.GetValue(fallback), parse.GetValue(spa), parse.GetValue(noWait), ct)));

        return new Command("sites", "Static sites of the project in use.") { deploy };
    }

    private static async Task DeployAsync(CliContext context, string? dir, string site, bool prod, string? fallback, bool spa, bool noWait,
        CancellationToken cancellationToken)
    {
        if (spa && fallback is not null && fallback != "index.html")
        {
            throw CliErrors.Usage("Pass either --spa or --fallback, not both.");
        }

        var chosenFallback = spa ? "index.html" : fallback;
        var folder = Path.GetFullPath(dir ?? ".", context.Host.WorkingDirectory);
        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        SiteInfoBody? info = null;
        await DbCommands.InProjectAsync(project, async () =>
        {
            info = await api.GetAsync($"/v1/sites/{Uri.EscapeDataString(site)}", CliJsonContext.Default.SiteInfoBody, cancellationToken,
                DbCommands.InProject(project)).ConfigureAwait(false);
        }).ConfigureAwait(false);
        var next = info?.Framework == "nextjs";
        if (next && chosenFallback is not null)
        {
            throw CliErrors.Usage($"{site} is a Next.js site, which takes no --spa or --fallback: the app answers every route itself.");
        }

        if (next)
        {
            if (!NamesStandalone(folder))
            {
                context.Output.Notice("No next.config file sets output: 'standalone'. Add it, or the build fails: Orvano runs the standalone server.");
            }
        }
        else if (LooksLikeNextSource(folder))
        {
            context.Output.Notice($"{folder} looks like a Next.js source, but {site} is a static site: its files are served as they are. " +
                "To render on the server, run orvano sites update " + site + " --framework nextjs first.");
        }

        using var source = next
            ? await SourceZip.PackAsync(folder, NextExcludedFolders, ExcludedFiles, new PackHints(
                "Pass the folder of the Next.js app, the one with package.json.",
                "has no files to deploy",
                "Pass the folder of the Next.js app, the one with package.json."), cancellationToken, IsLocalEnv).ConfigureAwait(false)
            : await SourceZip.PackAsync(folder, ExcludedFolders, ExcludedFiles, new PackHints(
            "Pass the built folder, such as dist or out.",
            "has no files to deploy",
            "Build the site first, then pass its output folder."), cancellationToken).ConfigureAwait(false);
        foreach (var link in source.Skipped)
        {
            context.Output.Notice($"Skipped {link}: symbolic links and special files are not uploaded.");
        }

        HttpContent Content()
        {
            var file = new StreamContent(new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read));
            file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            return new MultipartFormDataContent { { file, "archive", "site.zip" } };
        }

        var query = new List<string>();
        if (prod)
        {
            query.Add("promote=true");
        }

        if (chosenFallback is not null)
        {
            query.Add("fallback=" + Uri.EscapeDataString(chosenFallback));
        }

        var path = $"/v1/sites/{Uri.EscapeDataString(site)}/deployments{(query.Count > 0 ? "?" + string.Join('&', query) : "")}";
        var options = DbCommands.InProject(project) with { Timeout = UploadTimeout };
        SiteDeploymentBody? deployment = null;
        await DbCommands.InProjectAsync(project, async () =>
        {
            deployment = context.DryRun
                ? await api.DryRunContentAsync(HttpMethod.Post, path, Content, CliJsonContext.Default.SiteDeploymentBody, options, cancellationToken).ConfigureAwait(false)
                : await api.SendContentAsync(HttpMethod.Post, path, Content, CliJsonContext.Default.SiteDeploymentBody, options, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (next && deployment is not null && !context.DryRun && !noWait)
        {
            deployment = await FollowAsync(context, api, project, site, deployment, cancellationToken).ConfigureAwait(false);
        }

        var ready = deployment?.Status is null or "ready";
        var productionUrl = prod && ready && deployment?.Url is { } preview ? ProductionUrl(preview, site) : null;
        var result = new SiteDeployResult(context.DryRun ? true : null, project, deployment, productionUrl, source.Files, source.Skipped, source.Bytes);
        context.Output.Result(result, CliJsonContext.Default.SiteDeployResult, output =>
        {
            if (context.DryRun)
            {
                output.WriteLine($"Dry run: the server would make a deployment of {site} from {source.Files.Count} files ({Size(source.Bytes)} zipped). Nothing was deployed.");
                return;
            }

            if (deployment is null)
            {
                output.WriteLine("The server answered no deployment.");
                return;
            }

            if (deployment.Kind == "nextjs")
            {
                output.WriteLine(deployment.Status switch
                {
                    "ready" => $"Built {deployment.Id}: ready.",
                    "queued" or "building" => $"Uploaded {deployment.Id}: its build is {deployment.Status}. Follow it with orvano sites deployments logs {site} {deployment.Id}.",
                    _ => $"The build of {deployment.Id} ended {deployment.Status}.",
                });
                if (deployment.Status is not ("ready" or "queued" or "building"))
                {
                    return;
                }
            }
            else
            {
                output.WriteLine($"Deployed {deployment.Id}: {deployment.FileCount} files.");
            }

            if (deployment.Url is not null)
            {
                output.WriteLine($"Preview: {deployment.Url}");
            }

            if (productionUrl is not null)
            {
                output.WriteLine($"Production: {productionUrl}");
            }
            else if (prod && ready)
            {
                output.WriteLine("Promoted to production.");
            }
            else if (prod)
            {
                output.WriteLine("It goes to production when its build is ready.");
            }
        });

        if (deployment is { Kind: "nextjs", Status: not ("ready" or "queued" or "building") })
        {
            throw CliErrors.SiteBuildFailed(deployment.Id, deployment.Failure?.Reason, deployment.Failure?.ExitCode);
        }
    }

    /// <summary>Prints the build log as it comes (spec 0082, AC-16), then reads the deployment again for its result.</summary>
    private static async Task<SiteDeploymentBody> FollowAsync(CliContext context, ApiClient api, ProjectRef project, string site, SiteDeploymentBody deployment,
        CancellationToken cancellationToken)
    {
        var path = $"/v1/sites/{Uri.EscapeDataString(site)}/deployments/{Uri.EscapeDataString(deployment.Id)}";
        var options = DbCommands.InProject(project) with { Timeout = LogTimeout };
        var after = 0;
        while (true)
        {
            var page = await api.GetAsync($"{path}/logs?after={after}&limit=1000&wait={LogWaitSeconds}", CliJsonContext.Default.BuildLogPage, cancellationToken,
                options).ConfigureAwait(false);
            foreach (var line in page.Lines)
            {
                if (!context.Output.Json)
                {
                    context.Output.Notice(line.Stream == "system" ? $"orvano: {line.Text}" : line.Text);
                }
            }

            after = Math.Max(after, page.NextAfter);
            if (page.Done)
            {
                break;
            }
        }

        return await api.GetAsync(path, CliJsonContext.Default.SiteDeploymentBody, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false);
    }

    /// <summary>Whether a <c>next.config.*</c> in <paramref name="folder"/> names <c>standalone</c>.</summary>
    internal static bool NamesStandalone(string folder) =>
        Directory.Exists(folder) && Directory.EnumerateFiles(folder, "next.config.*").Any(file =>
            new FileInfo(file).Length < 1024 * 1024 && File.ReadAllText(file).Contains("standalone", StringComparison.Ordinal));

    /// <summary>Whether <paramref name="folder"/> looks like a Next.js source: a <c>next.config.*</c> beside <c>package.json</c>.</summary>
    internal static bool LooksLikeNextSource(string folder) =>
        Directory.Exists(folder) && File.Exists(Path.Combine(folder, "package.json")) && Directory.EnumerateFiles(folder, "next.config.*").Any();

    /// <summary>The production address from a preview one: <c>&lt;id&gt;--&lt;site&gt;.sites...</c> becomes <c>&lt;site&gt;.sites...</c>.</summary>
    internal static string? ProductionUrl(string previewUrl, string site)
    {
        if (!Uri.TryCreate(previewUrl, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var marker = "--" + site + ".";
        var host = uri.Host;
        var at = host.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        var builder = new UriBuilder(uri) { Host = host[(at + 2)..] };
        return builder.Uri.GetLeftPart(UriPartial.Authority);
    }

    private static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => $"{(bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)} KiB",
        _ => $"{(bytes / 1024.0 / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)} MiB",
    };
}
