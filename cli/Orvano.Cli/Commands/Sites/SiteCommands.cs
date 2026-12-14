using System.CommandLine;
using System.Globalization;
using System.Net.Http.Headers;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Commands.Functions;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Sites;

/// <summary>
/// <c>orvano sites deploy</c> (spec 0076, AC-15): zips a built folder and uploads it as a new deployment of a site,
/// with <c>--prod</c> to promote it and <c>--spa</c> or <c>--fallback</c> for a single page app. Every other
/// <c>orvano sites</c> command is generated from the contract (<c>cli/commands.yaml</c>).
/// </summary>
internal static class SiteCommands
{
    /// <summary>A site upload may take a while on a slow link; the server answers once the files are stored.</summary>
    private static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(10);

    /// <summary>The folders left out at any depth: point the command at the build output, not the project.</summary>
    internal static readonly IReadOnlyList<string> ExcludedFolders = [".git", ".orvano", "node_modules"];

    /// <summary>The files left out at any depth.</summary>
    internal static readonly IReadOnlyList<string> ExcludedFiles = [".DS_Store"];

    public static Command Create(CliHost host)
    {
        var dir = new Argument<string?>("dir") { Description = "The built folder to upload. Default the current folder.", Arity = ArgumentArity.ZeroOrOne };
        var site = new Option<string>("--site") { Description = "The site's name.", Required = true };
        var prod = new Option<bool>("--prod") { Description = "Serve the new deployment on the site's production address at once." };
        var fallback = new Option<string?>("--fallback") { Description = "The file to serve, with status 200, for a route with no file (such as index.html for a single page app)." };
        var spa = new Option<bool>("--spa") { Description = "The same as --fallback index.html." };
        var deploy = new Command("deploy", "Zip a built folder and upload it as a new deployment of a site. Prints its ID and preview address.")
        {
            dir, site, prod, fallback, spa,
        };
        deploy.SetAction(Cli.Action(host, (context, parse, ct) => DeployAsync(context, parse.GetValue(dir), parse.GetValue(site)!, parse.GetValue(prod),
            parse.GetValue(fallback), parse.GetValue(spa), ct)));

        return new Command("sites", "Static sites of the project in use.") { deploy };
    }

    private static async Task DeployAsync(CliContext context, string? dir, string site, bool prod, string? fallback, bool spa, CancellationToken cancellationToken)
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
        using var source = await SourceZip.PackAsync(folder, ExcludedFolders, ExcludedFiles, new PackHints(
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

        var productionUrl = prod && deployment?.Url is { } preview ? ProductionUrl(preview, site) : null;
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

            output.WriteLine($"Deployed {deployment.Id}: {deployment.FileCount} files.");
            if (deployment.Url is not null)
            {
                output.WriteLine($"Preview: {deployment.Url}");
            }

            if (productionUrl is not null)
            {
                output.WriteLine($"Production: {productionUrl}");
            }
            else if (prod)
            {
                output.WriteLine("Promoted to production.");
            }
        });
    }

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
