using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Orvano.Infrastructure.Api.RateLimiting;
using Orvano.Modules.Sites.Files;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Ids;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.Serving;

/// <summary>The <c>address</c> tag of a site request (spec 0083, "Observability").</summary>
internal static class SiteAddressKind
{
    public const string Site = "site";

    public const string Domain = "domain";
}

/// <summary>
/// The Sites host branch's handler (spec 0076, AC-6, AC-9, AC-10 and AC-11): the only thing that answers on a site host.
/// It reads no credential or cookie, sets no cookie, CSP or CORS header, counts each request in the <c>site_requests</c>
/// tier, and serves the deployment's files, the env script and the plain text <c>404</c>. Spec 0082 (AC-8) sends a
/// <c>nextjs</c> deployment's requests to <see cref="SsrForwarder"/> after the same steps;
/// <see cref="ServeAsync(HttpContext, SiteLabel, string, ProjectId?)"/> is the one entry point for a resolved label.
/// </summary>
internal sealed partial class SiteServer(SiteAddresses addresses, RouteCache routes, ManifestCache manifests, SiteFiles files, SitesMetrics metrics,
    ILogger<SiteServer> logger)
{
    public const string EnvScriptPath = "/__orvano/env.js";

    public const string EnvJsonPath = "/__orvano/env.json";

    private const string ReservedPrefix = "/__orvano/";

    private const string ReadyPrefix = "/_orvano/";

    private const string CacheControl = "public, max-age=0, must-revalidate";

    /// <summary>The site address the request's host names under the sites domain, or null; the branch's matcher.</summary>
    public SiteLabel? TryResolve(HttpContext context) => addresses.Base?.Match(context.Request.Headers.Host);

    /// <summary>Serves a request on a site address: its label comes from the host under the sites domain.</summary>
    public Task ServeAsync(HttpContext context) => ServeAsync(context, addresses.Base!.Match(context.Request.Headers.Host)!, SiteAddressKind.Site, null);

    /// <summary>
    /// Serves a request for a resolved site label (the 82/83 seam): a site address, or a custom domain resolved by the
    /// domains branch (spec 0083, AC-9). With <paramref name="project"/>, a route of another project answers <c>404</c>, so a
    /// site name taken over by another project between two host set reads is never served on this domain.
    /// </summary>
    public async Task ServeAsync(HttpContext context, SiteLabel label, string address, ProjectId? project)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(label);
        var response = context.Response;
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
        var getOrHead = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
        var route = await routes.FindAsync(label, context.RequestAborted).ConfigureAwait(false);
        if (route is not null && project is { } expected && route.ProjectId != expected)
        {
            // A custom domain's site name taken over by another project between two host set reads (spec 0083, AC-9).
            route = null;
        }

        var path = request.Path.Value ?? "/";
        if (route is { IsNextJs: true })
        {
            if (path.StartsWith(ReservedPrefix, StringComparison.Ordinal) || path.StartsWith(ReadyPrefix, StringComparison.Ordinal))
            {
                OwnHeaders(response, label);
                if (!getOrHead)
                {
                    await MethodNotAllowedAsync(context).ConfigureAwait(false);
                    return;
                }

                await EnvAsync(context, route, path).ConfigureAwait(false);
                return;
            }

            await ServerAsync(context, route, label).ConfigureAwait(false);
            return;
        }

        OwnHeaders(response, label);
        if (!getOrHead)
        {
            await MethodNotAllowedAsync(context).ConfigureAwait(false);
            return;
        }

        if (route is null)
        {
            await PlainAsync(context, StatusCodes.Status404NotFound, "Not found").ConfigureAwait(false);
            return;
        }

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

    /// <summary>A <c>nextjs</c> deployment (AC-8): its build state first, then the forward.</summary>
    private static async Task ServerAsync(HttpContext context, SiteRoute route, SiteLabel label)
    {
        var response = context.Response;
        switch (route.Status)
        {
            case SiteDeploymentStates.Queued or SiteDeploymentStates.Building:
                OwnHeaders(response, label);
                response.Headers.RetryAfter = "10";
                await SsrForwarder.PlainAsync(context, StatusCodes.Status503ServiceUnavailable, "This deployment is still building").ConfigureAwait(false);
                return;
            case SiteDeploymentStates.Expired:
                OwnHeaders(response, label);
                await SsrForwarder.PlainAsync(context, StatusCodes.Status410Gone, "This deployment was removed; deploy again").ConfigureAwait(false);
                return;
            case SiteDeploymentStates.Ready when route.ImageId is not null:
                await context.RequestServices.GetRequiredService<SsrForwarder>().ForwardAsync(context, route, label).ConfigureAwait(false);
                return;
            default:
                OwnHeaders(response, label);
                await SsrForwarder.PlainAsync(context, StatusCodes.Status404NotFound, "Not found").ConfigureAwait(false);
                return;
        }
    }

    /// <summary>The headers every answer Orvano makes itself on a site host carries.</summary>
    private static void OwnHeaders(HttpResponse response, SiteLabel label)
    {
        response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        if (label.Deployment is not null)
        {
            response.Headers["X-Robots-Tag"] = "noindex";
        }
    }

    private static Task MethodNotAllowedAsync(HttpContext context)
    {
        context.Response.Headers.Allow = "GET, HEAD";
        return PlainAsync(context, StatusCodes.Status405MethodNotAllowed, "Method not allowed");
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
