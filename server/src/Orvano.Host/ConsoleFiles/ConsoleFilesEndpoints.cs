using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Errors;

namespace Orvano.Host.ConsoleFiles;

/// <summary>
/// Serves the console's static export at <c>/console</c> (spec 0003, "Host: serving /console").
/// The cases and their order follow the spec's HTTP surface table, which the console's test server
/// (<c>console/scripts/serve-export.mjs</c>) mirrors. Outside <c>/console</c> only a browser on the plain address sees
/// a change: it is sent to the console (spec 0104, AC-8). When the console has an address of its own (spec 0105), the
/// API host sends browsers there and keeps only the unsubscribe page and the files a page loads.
/// </summary>
internal static partial class ConsoleFilesEndpoints
{
    public const string PathPrefix = "/console";

    /// <summary>The console files are missing (spec 0003, renamed by spec 0006).</summary>
    internal static readonly ErrorDefinition NotBuilt = new(
        "console.not_built",
        StatusCodes.Status503ServiceUnavailable,
        "Console not built",
        "The server has no built console files. Build the console, or use an image that includes it.",
        "Build it with `pnpm --filter @orvano/console build` and point `Console:RootPath` at `console/out`, or open the console dev server from the AppHost.");

    private const string IndexFile = "index.html";
    private const string NotFoundFile = "404.html";
    private const string ImmutableAssetsPrefix = "/assets/";

    // Under /console: the one page end users open, from emails they keep (spec 0054), so it stays on the API address.
    private const string UnsubscribePath = "/unsubscribe";
    private const string NoCache = "no-cache";
    private const string Immutable = "public, max-age=31536000, immutable";

    public static WebApplication MapConsoleFiles(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<ConsoleFilesOptions>>().Value;
        var root = Path.GetFullPath(options.RootPath, app.Environment.ContentRootPath);
        var files = new ConsoleRootFileProvider(root);
        app.Lifetime.ApplicationStopped.Register(files.Dispose);

        if (!File.Exists(Path.Combine(root, IndexFile)))
        {
            LogConsoleNotBuilt(app.Logger, root);
        }

        var policy = ContentSecurityPolicy(app.Configuration["GitHub:WebUrl"]);
        var hosts = app.Services.GetRequiredService<ConsoleHost>();
        var publicUrl = app.Services.GetRequiredService<PublicUrl>();
        app.Use((context, next) => SendBrowserToConsoleAsync(context, next, hosts, publicUrl));
        app.Map(PathPrefix, branch =>
        {
            branch.Use((context, next) => AddHeadersAsync(context, next, policy));
            branch.Use((context, next) => SendToOwnHostAsync(context, next, files, hosts, publicUrl));
            branch.Use((context, next) => HandleCasesBeforeFilesAsync(context, next, files));
            // The slash redirect happens above, with a relative Location: the framework's own writes an absolute
            // http:// address, which behind Caddy would send the browser through plain HTTP first.
            branch.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files, RedirectToAppendTrailingSlash = false });
            branch.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = files,
                OnPrepareResponse = file => file.Context.Response.Headers.CacheControl =
                    file.Context.Request.Path.StartsWithSegments(ImmutableAssetsPrefix.TrimEnd('/'), StringComparison.Ordinal)
                        ? Immutable
                        : NoCache,
            });
            branch.Run(context => WriteNotFoundAsync(context, files));
        });

        return app;
    }

    /// <summary>
    /// The console's policy: no framing, and forms may post only to the console's origin and to GitHub's web origin,
    /// where the GitHub App wizard posts its manifest (spec 0066, AC-16). A bad <c>GitHub:WebUrl</c> stops startup in
    /// the GitHub module's options check, so this falls back to github.com only for that failed start.
    /// </summary>
    internal static string ContentSecurityPolicy(string? gitHubWebUrl)
    {
        var web = Uri.TryCreate(string.IsNullOrWhiteSpace(gitHubWebUrl) ? "https://github.com" : gitHubWebUrl, UriKind.Absolute, out var parsed)
            && parsed.Scheme is "https" or "http"
            ? parsed.GetLeftPart(UriPartial.Authority)
            : "https://github.com";
        return $"frame-ancestors 'none'; form-action 'self' {web}";
    }

    /// <summary>
    /// A person who opens the server's plain address lands on the console (spec 0104, AC-8); a client that does not
    /// ask for HTML gets the API's answer as before. The site, custom domain and function domain hosts never get here:
    /// their branches of the shared pipeline end before this.
    /// </summary>
    private static Task SendBrowserToConsoleAsync(HttpContext context, Func<Task> next, ConsoleHost hosts, PublicUrl publicUrl)
    {
        var request = context.Request;
        if (request.Path != "/" || !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) || !NamesHtml(request.Headers.Accept))
        {
            return next();
        }

        var response = context.Response;
        response.StatusCode = StatusCodes.Status302Found;
        response.Headers.Location = hosts.Of(context) is HostKind.Api ? publicUrl.Console(PathPrefix + "/") : $"{request.PathBase}{PathPrefix}/";
        response.Headers.CacheControl = "no-store";
        response.Headers.Vary = "Accept";
        return Task.CompletedTask;
    }

    /// <summary>
    /// With a console address set (spec 0105, AC-5), a page on the wrong host is sent to the same path and query on the
    /// right one; the browser carries the fragment over. A temporary redirect, so taking the console address away again
    /// works at once. The target's host comes from the settings and its path always follows <c>/console</c>.
    /// </summary>
    private static Task SendToOwnHostAsync(HttpContext context, Func<Task> next, ConsoleRootFileProvider files, ConsoleHost hosts, PublicUrl publicUrl)
    {
        var request = context.Request;
        var unsubscribe = request.Path.StartsWithSegments(UnsubscribePath, StringComparison.Ordinal);
        var origin = hosts.Of(context) switch
        {
            HostKind.Console when unsubscribe => publicUrl.Origin,
            HostKind.Api when !unsubscribe && !IsPageAsset(request.Path, files) => publicUrl.ConsoleOrigin,
            _ => null,
        };
        if (origin is null || !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)))
        {
            return next();
        }

        var response = context.Response;
        response.StatusCode = StatusCodes.Status302Found;
        response.Headers.Location = origin + PathPrefix + request.Path.ToUriComponent() + request.QueryString.ToUriComponent();
        response.Headers.CacheControl = "no-store";
        return Task.CompletedTask;
    }

    // What the unsubscribe page loads: the hashed files and other files that are no page.
    private static bool IsPageAsset(PathString path, ConsoleRootFileProvider files) =>
        path.Value is { Length: > 1 } value
        && (value.StartsWith(ImmutableAssetsPrefix, StringComparison.Ordinal)
            || (!value.EndsWith(".html", StringComparison.OrdinalIgnoreCase) && files.GetFileInfo(value).Exists));

    // text/html by name: */* is what curl and the SDKs send, so a wildcard keeps the API's answer.
    private static bool NamesHtml(StringValues accept) =>
        MediaTypeHeaderValue.TryParseList(accept, out var types)
        && types.Any(type => type.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) && type.Quality is not 0);

    // Registered first, so redirects and errors carry the headers too.
    private static Task AddHeadersAsync(HttpContext context, Func<Task> next, string policy)
    {
        var response = context.Response;
        response.OnStarting(() =>
        {
            var headers = response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            headers.XFrameOptions = "DENY";
            headers.ContentSecurityPolicy = policy;

            // Static files and the 503 set their own; everything else (redirects, 404, 405) is no-cache.
            if (string.IsNullOrEmpty(headers.CacheControl))
            {
                headers.CacheControl = NoCache;
            }

            return Task.CompletedTask;
        });

        return next();
    }

    private static Task HandleCasesBeforeFilesAsync(HttpContext context, Func<Task> next, ConsoleRootFileProvider files)
    {
        var request = context.Request;
        var response = context.Response;

        // Checked per request, so building the console while the host runs works without a restart.
        if (!files.GetFileInfo(IndexFile).Exists)
        {
            response.Headers.CacheControl = "no-store";
            return ProblemWriter.For(context).WriteAsync(context, NotBuilt, "The console files are missing on this server.");
        }

        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            response.Headers.Allow = "GET, HEAD";
            return Task.CompletedTask;
        }

        if (!request.Path.HasValue || request.Path.Value.Length == 0)
        {
            response.StatusCode = StatusCodes.Status308PermanentRedirect;
            response.Headers.Location = $"{request.PathBase}/{request.QueryString}";
            return Task.CompletedTask;
        }

        var path = request.Path.Value;
        if (!path.EndsWith('/') && files.GetFileInfo($"{path}/{IndexFile}").Exists)
        {
            response.StatusCode = StatusCodes.Status301MovedPermanently;
            response.Headers.Location = $"{request.PathBase}{path}/{request.QueryString}";
            return Task.CompletedTask;
        }

        return next();
    }

    private static async Task WriteNotFoundAsync(HttpContext context, ConsoleRootFileProvider files)
    {
        var response = context.Response;
        response.StatusCode = StatusCodes.Status404NotFound;

        var page = files.GetFileInfo(NotFoundFile);
        if (!page.Exists)
        {
            return;
        }

        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength = page.Length;
        if (HttpMethods.IsHead(context.Request.Method))
        {
            return;
        }

        await response.SendFileAsync(page, context.RequestAborted);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The console files are missing: no index.html in {ConsoleRoot}. Requests under /console answer 503 console.not_built until the folder holds a console build.")]
    private static partial void LogConsoleNotBuilt(ILogger logger, string consoleRoot);
}
