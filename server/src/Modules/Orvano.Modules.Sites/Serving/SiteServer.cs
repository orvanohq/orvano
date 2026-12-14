using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Orvano.Infrastructure.Api.RateLimiting;
using Orvano.Modules.Sites.Files;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Serving;

/// <summary>
/// The Sites host branch's handler (spec 0076, AC-6, AC-9, AC-10 and AC-11): the only thing that answers on a site host.
/// It reads no credential or cookie, sets no cookie, CSP or CORS header, counts each request in the <c>site_requests</c>
/// tier, and serves the deployment's files, the env script and the plain text <c>404</c>.
/// </summary>
/// <summary>The <c>address</c> tag of a site request (spec 0083, "Observability").</summary>
internal static class SiteAddressKind
{
    public const string Site = "site";

    public const string Domain = "domain";
}

internal sealed partial class SiteServer(SiteAddresses addresses, RouteCache routes, ManifestCache manifests, SiteFiles files, SitesMetrics metrics,
    ILogger<SiteServer> logger)
{
    public const string EnvScriptPath = "/__orvano/env.js";

    public const string EnvJsonPath = "/__orvano/env.json";

    private const string ReservedPrefix = "/__orvano/";

    private const string CacheControl = "public, max-age=0, must-revalidate";

    /// <summary>Whether the request's host is a site address under the sites domain; the branch's matcher.</summary>
    public bool Matches(HttpContext context) => addresses.Base?.Match(context.Request.Headers.Host) is not null;

    /// <summary>Serves a request on a site address: its label comes from the host under the sites domain.</summary>
    public Task ServeAsync(HttpContext context) => ServeAsync(context, addresses.Base!.Match(context.Request.Headers.Host)!, SiteAddressKind.Site, null);

    /// <summary>
    /// Serves a request for a resolved site label (the 82/83 seam): a site address, or a custom domain resolved by the
    /// domains branch (spec 0083, AC-9). With <paramref name="project"/>, a route of another project answers <c>404</c>, so a
    /// site name taken over by another project between two host set reads is never served on this domain.
    /// </summary>
    public async Task ServeAsync(HttpContext context, SiteLabel label, string address, ProjectId? project)
    {
        var response = context.Response;
        response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        if (label.Deployment is not null)
        {
            response.Headers["X-Robots-Tag"] = "noindex";
        }

        var environment = label.Deployment is null ? "production" : "preview";
        response.OnCompleted(() =>
        {
            metrics.Request(environment, response.StatusCode, address);
            return Task.CompletedTask;
        });

        context.Features.Set(new SiteRequestRateLimit());
        if (!await context.RequestServices.GetRequiredService<IRateLimitGate>().TryEnterAsync(context).ConfigureAwait(false))
        {
            return;
        }

        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            response.Headers.Allow = "GET, HEAD";
            await PlainAsync(context, StatusCodes.Status405MethodNotAllowed, "Method not allowed").ConfigureAwait(false);
            return;
        }

        var route = await routes.FindAsync(label, context.RequestAborted).ConfigureAwait(false);
        if (route is null || (project is { } expected && route.ProjectId != expected))
        {
            await PlainAsync(context, StatusCodes.Status404NotFound, "Not found").ConfigureAwait(false);
            return;
        }

        var path = request.Path.Value ?? "/";
        if (path.StartsWith(ReservedPrefix, StringComparison.Ordinal))
        {
            await EnvAsync(context, route, path).ConfigureAwait(false);
            return;
        }

        var manifest = await manifests.GetAsync(route.ProjectId, route.DeploymentId, context.RequestAborted).ConfigureAwait(false);
        switch (SitePaths.Resolve(path.Length == 0 ? "/" : path, manifest, route.Fallback))
        {
            case PathAnswer.Redirect redirect:
                response.StatusCode = StatusCodes.Status308PermanentRedirect;
                response.Headers.Location = new PathString(redirect.Location).ToUriComponent() + request.QueryString.ToUriComponent();
                response.Headers.CacheControl = CacheControl;
                await PlainAsync(context, StatusCodes.Status308PermanentRedirect, "Moved").ConfigureAwait(false);
                return;
            case PathAnswer.File file:
                await FileAsync(context, route, label, file).ConfigureAwait(false);
                return;
            default:
                await PlainAsync(context, StatusCodes.Status404NotFound, "Not found").ConfigureAwait(false);
                return;
        }
    }

    private async Task FileAsync(HttpContext context, SiteRoute route, SiteLabel label, PathAnswer.File file)
    {
        var stream = files.OpenRead(route.ProjectId, route.SiteId, file.Entry.Sha256);
        if (stream is null)
        {
            // A delete raced the read: the route is gone or going.
            routes.Forget(label);
            LogMissingBlob(logger, route.ProjectId.ToString(), route.SiteId.ToString(), route.DeploymentId.ToString());
            await PlainAsync(context, StatusCodes.Status404NotFound, "Not found").ConfigureAwait(false);
            return;
        }

        await using (stream.ConfigureAwait(false))
        {
            var response = context.Response;
            var contentType = SitePaths.ContentTypeOf(file.Path);
            response.Headers.CacheControl = CacheControl;
            if (file.Status != StatusCodes.Status200OK)
            {
                // The 404 page: no ranges and no 304, just the page with its status.
                response.StatusCode = file.Status;
                response.ContentType = contentType;
                response.ContentLength = file.Entry.Size;
                if (!HttpMethods.IsHead(context.Request.Method))
                {
                    await stream.CopyToAsync(response.Body, context.RequestAborted).ConfigureAwait(false);
                }

                return;
            }

            var result = TypedResults.Stream(stream, contentType, enableRangeProcessing: true,
                entityTag: new EntityTagHeaderValue(file.Entry.ETag));
            await result.ExecuteAsync(context).ConfigureAwait(false);
        }
    }

    private static async Task EnvAsync(HttpContext context, SiteRoute route, string path)
    {
        var (body, tag, type) = path switch
        {
            EnvScriptPath => (route.Env.Script, route.Env.ScriptTag, "text/javascript; charset=utf-8"),
            EnvJsonPath => (route.Env.Json, route.Env.JsonTag, "application/json; charset=utf-8"),
            _ => ((byte[]?)null, "", ""),
        };
        if (body is null)
        {
            await PlainAsync(context, StatusCodes.Status404NotFound, "Not found").ConfigureAwait(false);
            return;
        }

        var response = context.Response;
        response.Headers.CacheControl = "no-cache";
        response.Headers.ETag = tag;
        var sent = context.Request.GetTypedHeaders().IfNoneMatch;
        if (sent is { Count: > 0 } && sent.Any(t => t.Equals(EntityTagHeaderValue.Any) || t.Tag == tag))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = type;
        response.ContentLength = body.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
        }
    }

    private static async Task PlainAsync(HttpContext context, int status, string text)
    {
        var response = context.Response;
        var body = Encoding.UTF8.GetBytes(text + "\n");
        response.StatusCode = status;
        response.ContentType = "text/plain; charset=utf-8";
        response.ContentLength = body.Length;
        if (status != StatusCodes.Status308PermanentRedirect)
        {
            response.Headers.CacheControl = "no-cache";
        }

        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A file of deployment {DeploymentId} of site {SiteId} in project {ProjectId} is missing on disk")]
    private static partial void LogMissingBlob(ILogger logger, string projectId, string siteId, string deploymentId);
}
