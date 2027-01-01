using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Executor;
using Orvano.Modules.Sites.Persistence;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Sites.Serving;

/// <summary>At most <c>Sites:Ssr:MaxConcurrentPerAddress</c> SSR requests of one client address at once on this process (AC-8).</summary>
internal sealed class SsrAddressGate
{
    private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);

    public bool TryEnter(string address, int max)
    {
        while (true)
        {
            var current = _counts.GetOrAdd(address, 0);
            if (current >= max)
            {
                return false;
            }

            if (_counts.TryUpdate(address, current + 1, current))
            {
                return true;
            }
        }
    }

    public void Leave(string address)
    {
        while (_counts.TryGetValue(address, out var current))
        {
            if (current <= 1 ? _counts.TryRemove(new KeyValuePair<string, int>(address, current)) : _counts.TryUpdate(address, current - 1, current))
            {
                return;
            }
        }
    }
}

/// <summary>
/// Forwards one request on an SSR address to the deployment's instances through the executor (spec 0082, AC-8 and
/// AC-11): builds the <see cref="SandboxSiteRequest"/> from the route, the <c>Sites:Ssr</c> limits and the environment
/// (the address's env, then the project's secrets, then Orvano's four names), streams the body both ways, and maps every
/// failure before the answer to plain text. It logs IDs, outcomes and problem codes only: never a path, header, env
/// value, secret or body.
/// </summary>
internal sealed partial class SsrForwarder(
    IExecutorClient executor,
    RouteCache routes,
    NpgsqlDataSource database,
    SsrAddressGate gate,
    SiteNoticeGate notices,
    SitesMetrics metrics,
    IOptions<SitesOptions> options,
    ILogger<SsrForwarder> logger)
{
    public const int MaxEnvNames = 200;

    public const int MaxEnvBytes = 128 * 1024;

    /// <summary>How long past <c>TimeoutSeconds</c> Orvano waits for the head before it answers <c>504</c> itself (the executor's cold start).</summary>
    public static readonly TimeSpan HeadGrace = TimeSpan.FromSeconds(60);

    private const string Allow = "GET, HEAD, POST, PUT, PATCH, DELETE, OPTIONS";

    private const int CopyBuffer = 16 * 1024;

    public async Task ForwardAsync(HttpContext context, SiteRoute route, SiteLabel label)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(route);
        var request = context.Request;
        var settings = options.Value.Ssr;
        if (HttpMethods.IsConnect(request.Method) || HttpMethods.IsTrace(request.Method))
        {
            context.Response.Headers.Allow = Allow;
            await PlainAsync(context, StatusCodes.Status405MethodNotAllowed, "Method not allowed").ConfigureAwait(false);
            return;
        }

        if (request.Headers.ContainsKey("Upgrade"))
        {
            await PlainAsync(context, StatusCodes.Status501NotImplemented, "WebSockets are not served on this site yet").ConfigureAwait(false);
            return;
        }

        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget is { Length: > 0 } sent
            ? sent
            : request.Path.ToUriComponent() + request.QueryString.ToUriComponent();
        if (Encoding.UTF8.GetByteCount(raw) > SsrHeaders.MaxTargetBytes)
        {
            await PlainAsync(context, StatusCodes.Status414UriTooLong, "Request target too long").ConfigureAwait(false);
            return;
        }

        var target = SsrHeaders.Target(raw) ?? (request.Path.ToUriComponent() is { Length: > 0 } p ? p : "/", request.QueryString.HasValue ? request.QueryString.Value![1..] : null);
        var maxBody = settings.MaxRequestBodyBytes;
        if (request.ContentLength > maxBody)
        {
            await PlainAsync(context, StatusCodes.Status413PayloadTooLarge, "Request body too large").ConfigureAwait(false);
            return;
        }

        var host = request.Host.Value ?? "";
        var clientAddress = context.Features.Get<RequestContextFeature>()?.ClientIp?.ToString();
        var headers = SsrHeaders.ForRequest(request.Headers, clientAddress, request.Scheme, host);
        if (headers is null)
        {
            await PlainAsync(context, StatusCodes.Status431RequestHeaderFieldsTooLarge, "Request headers too large").ConfigureAwait(false);
            return;
        }

        var gateKey = clientAddress ?? "";
        if (!gate.TryEnter(gateKey, settings.MaxConcurrentPerAddress))
        {
            context.Response.Headers.RetryAfter = "2";
            await PlainAsync(context, StatusCodes.Status503ServiceUnavailable, "Too many requests at once").ConfigureAwait(false);
            return;
        }

        try
        {
            var env = await EnvironmentAsync(context, route).ConfigureAwait(false);
            if (env is null)
            {
                await PlainAsync(context, StatusCodes.Status500InternalServerError, "This site could not start").ConfigureAwait(false);
                return;
            }

            var http = new SandboxSiteHttp(request.Method, target.Path, target.Query, host, headers);
            var limits = new SandboxSiteLimits(settings.MemoryMb, settings.Cpus, settings.TimeoutSeconds * 1000, settings.MaxDurationSeconds * 1000,
                settings.Instances, settings.RequestsPerInstance, maxBody);
            await SendAsync(context, route, label, http, limits, env, retried: false).ConfigureAwait(false);
        }
        finally
        {
            gate.Leave(gateKey);
        }
    }

    private async Task SendAsync(HttpContext context, SiteRoute route, SiteLabel label, SandboxSiteHttp http, SandboxSiteLimits limits,
        Dictionary<string, string> env, bool retried)
    {
        var request = context.Request;
        var settings = options.Value.Ssr;
        var hasBody = request.ContentLength > 0 || request.Headers.TransferEncoding.Count > 0;
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = null;
        }

        var body = hasBody ? new CappedStream(request.Body, limits.MaxBodyBytes) : null;
        var spec = new SandboxSiteRequest(route.ProjectId.ToString(), route.ImageId ?? "", route.InstanceKey, limits, env, http);
        using var whole = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        whole.CancelAfter(TimeSpan.FromSeconds(settings.MaxDurationSeconds) + HeadGrace);
        using var head = CancellationTokenSource.CreateLinkedTokenSource(whole.Token);
        head.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds) + HeadGrace);
        var started = Stopwatch.GetTimestamp();
        ExecutorSiteAnswer answer;
        try
        {
            answer = await executor.SiteRequestAsync(spec, body, hasBody ? request.ContentLength : null, head.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (body is { Exceeded: true } && exception is HttpRequestException or IOException or OperationCanceledException
            or ExecutorUnavailableException or ExecutorProblemException)
        {
            await FailAsync(context, route, StatusCodes.Status413PayloadTooLarge, "Request body too large", "body_too_large").ConfigureAwait(false);
            return;
        }
        catch (ExecutorProblemException problem) when (problem.Problem.Code == SandboxErrors.ImageNotFound.Code)
        {
            routes.Forget(label);
            LogImageMissing(logger, route.ProjectId, route.DeploymentId);
            if (!retried && !hasBody)
            {
                var again = await routes.FindAsync(label, context.RequestAborted).ConfigureAwait(false);

                // The address may name another deployment by now, which gets its own environment; another site, of this
                // project or not, is never this request's (SR-35).
                if (again is { IsNextJs: true, Status: Wire.Sites.SiteDeploymentStates.Ready, ImageId: not null }
                    && again.ProjectId == route.ProjectId && again.SiteId == route.SiteId)
                {
                    if (await EnvironmentAsync(context, again).ConfigureAwait(false) is not { } fresh)
                    {
                        await PlainAsync(context, StatusCodes.Status500InternalServerError, "This site could not start").ConfigureAwait(false);
                        return;
                    }

                    await SendAsync(context, again, label, http, limits, fresh, retried: true).ConfigureAwait(false);
                    return;
                }
            }

            // Spec 0092, AC-18: after an instance restore the image is being built again from the kept source.
            if (await RebuildingAsync(route, context.RequestAborted).ConfigureAwait(false))
            {
                context.Response.Headers.RetryAfter = RebuildRetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await FailAsync(context, route, StatusCodes.Status503ServiceUnavailable, $"This site is being rebuilt ({SitesErrors.Rebuilding.Code})",
                    SitesErrors.Rebuilding.Code).ConfigureAwait(false);
                return;
            }

            await FailAsync(context, route, StatusCodes.Status502BadGateway, "This site could not answer", problem.Problem.Code).ConfigureAwait(false);
            return;
        }
        catch (ExecutorProblemException problem)
        {
            var (status, text, retryAfter) = Map(problem.Problem.Code);
            if (retryAfter is not null)
            {
                context.Response.Headers.RetryAfter = retryAfter;
            }

            await FailAsync(context, route, status, text, problem.Problem.Code).ConfigureAwait(false);
            return;
        }
        catch (ExecutorUnavailableException)
        {
            context.Response.Headers.RetryAfter = "10";
            await FailAsync(context, route, StatusCodes.Status503ServiceUnavailable, "This site is unavailable", "executor_unavailable").ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            await FailAsync(context, route, StatusCodes.Status504GatewayTimeout, "This site did not answer in time", "timeout").ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await using (answer.ConfigureAwait(false))
        {
            var headMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var status = answer.Head.Status;
            if (status is < 200 or > 599)
            {
                await FailAsync(context, route, StatusCodes.Status502BadGateway, "This site could not answer", "bad_status").ConfigureAwait(false);
                return;
            }

            metrics.SsrRequest(route.Production ? "production" : "preview", status, answer.Head.ColdStart, headMs);
            WriteHead(context, route, answer.Head);
            await CopyBodyAsync(context, answer, status, whole.Token).ConfigureAwait(false);
        }
    }

    private void WriteHead(HttpContext context, SiteRoute route, SandboxSiteHead head)
    {
        var response = context.Response;
        response.StatusCode = head.Status;
        var named = SsrHeaders.ConnectionNamed(head.Headers);
        var host = context.Request.Host.Value ?? "";
        var dropped = 0;
        foreach (var header in head.Headers)
        {
            if (!SsrHeaders.Passes(header.Name, named))
            {
                continue;
            }

            if (header.Name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) && !SsrHeaders.CookieAllowed(header.Value, host))
            {
                dropped++;
                continue;
            }

            response.Headers.Append(header.Name, header.Value);
        }

        if (dropped > 0)
        {
            metrics.CookiesDropped(dropped);
            LogCookiesDropped(logger, route.ProjectId, route.SiteId, dropped);
            notices.CookiesDropped(route.ProjectId, route.SiteId, route.Site, dropped);
        }

        response.Headers.XContentTypeOptions = "nosniff";
        if (!response.Headers.ContainsKey("Referrer-Policy"))
        {
            response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        }

        if (!route.Production)
        {
            response.Headers["X-Robots-Tag"] = "noindex";
        }
    }

    private static async Task CopyBodyAsync(HttpContext context, ExecutorSiteAnswer answer, int status, CancellationToken cancellationToken)
    {
        var noBody = HttpMethods.IsHead(context.Request.Method) || status is StatusCodes.Status204NoContent
            or StatusCodes.Status205ResetContent or StatusCodes.Status304NotModified;
        if (noBody)
        {
            await context.Response.StartAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        var buffer = new byte[CopyBuffer];
        try
        {
            await context.Response.StartAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                var read = await answer.Body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            // The answer started: the client must see a cut answer, never a false end.
            context.Abort();
        }
    }

    /// <summary>The instance's environment (AC-11), or null when the secrets did not open or the caps are passed.</summary>
    private async Task<Dictionary<string, string>?> EnvironmentAsync(HttpContext context, SiteRoute route)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var left = new List<string>();
        foreach (var (name, value) in route.EnvValues)
        {
            if (SandboxEnv.IsReservedForSites(name))
            {
                left.Add(name);
                continue;
            }

            env[name] = value;
        }

        var secrets = await context.RequestServices.GetRequiredService<IRunSecrets>().OpenAsync(route.ProjectId, context.RequestAborted).ConfigureAwait(false);
        if (secrets is null)
        {
            return null;
        }

        foreach (var (name, value) in secrets)
        {
            if (SandboxEnv.IsReservedForSites(name))
            {
                left.Add(name);
                continue;
            }

            env[name] = value;
        }

        env["ORVANO_ENVIRONMENT"] = route.Production ? "production" : "preview";
        env["ORVANO_SITE"] = route.Site;
        env["ORVANO_DEPLOYMENT"] = route.DeploymentId.ToString();
        if (options.Value.Ssr.ApiUrl is { Length: > 0 } apiUrl)
        {
            env["ORVANO_API_URL"] = apiUrl;
        }

        if (left.Count > 0)
        {
            LogReservedLeftOut(logger, route.ProjectId, route.SiteId, left.Count);
            notices.ReservedLeftOut(route.ProjectId, route.SiteId, route.Site, left);
        }

        var bytes = env.Sum(e => Encoding.UTF8.GetByteCount(e.Key) + Encoding.UTF8.GetByteCount(e.Value) + 2);
        if (env.Count > MaxEnvNames || bytes > MaxEnvBytes)
        {
            LogEnvTooLarge(logger, route.ProjectId, route.SiteId, env.Count, bytes);
            return null;
        }

        return env;
    }

    private static (int Status, string Text, string? RetryAfter) Map(string code) => code switch
    {
        _ when code == SandboxErrors.Busy.Code => (StatusCodes.Status503ServiceUnavailable, "This site is busy", "2"),
        _ when code == SandboxErrors.DockerUnavailable.Code => (StatusCodes.Status503ServiceUnavailable, "This site is unavailable", "10"),
        _ when code == SandboxErrors.Timeout.Code => (StatusCodes.Status504GatewayTimeout, "This site did not answer in time", null),
        _ when code == SandboxErrors.BodyTooLarge.Code => (StatusCodes.Status413PayloadTooLarge, "Request body too large", null),
        _ when code == SandboxErrors.InvalidRequest.Code || code == SandboxErrors.LimitOutOfRange.Code =>
            (StatusCodes.Status500InternalServerError, "This site could not start", null),
        _ => (StatusCodes.Status502BadGateway, "This site could not answer", null),
    };

    /// <summary>The <c>Retry-After</c> seconds of a <c>site.rebuilding</c> answer (spec 0092, AC-18).</summary>
    public const int RebuildRetryAfterSeconds = 30;

    // Whether the deployment's image rebuild after a restore is queued or running (spec 0092, AC-18), read under the project wall.
    private async Task<bool> RebuildingAsync(SiteRoute route, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SitesSql.UseProjectAsync(connection, transaction, route.ProjectId, cancellationToken).ConfigureAwait(false);
        await using var command = SitesSql.Command(
            "SELECT rebuild_queued_at IS NOT NULL FROM sites.deployments WHERE project_id = $1 AND id = $2", connection, transaction,
            SitesSql.Uuid(route.ProjectId.Value), SitesSql.Uuid(route.DeploymentId.Value));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private async Task FailAsync(HttpContext context, SiteRoute route, int status, string text, string outcome)
    {
        LogFailed(logger, route.ProjectId, route.SiteId, route.DeploymentId, outcome);
        metrics.SsrRequest(route.Production ? "production" : "preview", status, false, 0);
        if (context.Response.HasStarted)
        {
            context.Abort();
            return;
        }

        await PlainAsync(context, status, text).ConfigureAwait(false);
    }

    /// <summary>A short plain text answer with <c>Cache-Control: no-store</c>.</summary>
    public static async Task PlainAsync(HttpContext context, int status, string text)
    {
        var response = context.Response;
        var body = Encoding.UTF8.GetBytes(text + "\n");
        response.StatusCode = status;
        response.ContentType = "text/plain; charset=utf-8";
        response.ContentLength = body.Length;
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "SSR request to deployment {DeploymentId} of site {SiteId} in project {ProjectId} failed: {Outcome}")]
    private static partial void LogFailed(ILogger logger, ProjectId projectId, SiteId siteId, SiteDeploymentId deploymentId, string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The executor has no image for deployment {DeploymentId} in project {ProjectId}")]
    private static partial void LogImageMissing(ILogger logger, ProjectId projectId, SiteDeploymentId deploymentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Site {SiteId} in project {ProjectId} set {Count} cookies for another host, dropped")]
    private static partial void LogCookiesDropped(ILogger logger, ProjectId projectId, SiteId siteId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Site {SiteId} in project {ProjectId}: {Count} env or secret names are reserved and were left out")]
    private static partial void LogReservedLeftOut(ILogger logger, ProjectId projectId, SiteId siteId, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Site {SiteId} in project {ProjectId}: the environment has {Names} names and {Bytes} bytes, past the caps")]
    private static partial void LogEnvTooLarge(ILogger logger, ProjectId projectId, SiteId siteId, int names, int bytes);

    /// <summary>A request body read that throws once it passes the cap (AC-8: <c>Sites:Ssr:MaxRequestBodyMb</c>).</summary>
    private sealed class CappedStream(Stream inner, long max) : Stream
    {
        private long _read;

        public bool Exceeded { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Read asynchronously.");

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            _read += read;
            if (_read > max)
            {
                Exceeded = true;
                throw new IOException("The request body passed its cap.");
            }

            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
