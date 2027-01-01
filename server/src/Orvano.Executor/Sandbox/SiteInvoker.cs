using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Orvano.Executor.Api;
using Orvano.Executor.Docker;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Sandbox;

/// <summary>
/// One site request (spec 0082, AC-9 and AC-10): check the spec, admit it to an instance of its warm key (several
/// requests share one), start that instance when it is new, forward the request with its body as a stream, and answer
/// one JSON head line then the body as it comes. A failure before the head answers a problem; after it, the connection
/// is cut without the chunked end.
/// </summary>
internal sealed class SiteInvoker(
    DockerClient docker,
    DockerGate gate,
    StartupCleanup cleanup,
    RunPool pool,
    RunInvoker runs,
    SandboxContainers containers,
    ContainerDeath death,
    SiteLogBuffer siteLogs,
    Naming naming,
    IHttpClientFactory httpClients,
    IOptions<ExecutorSettings> options,
    ExecutorMetrics metrics,
    TimeProvider time,
    ILogger<SiteInvoker> logger)
{
    /// <summary>The named client that talks to site instances over pooled keep alive connections, never through a proxy.</summary>
    public const string ClientName = "sandbox-sites";

    private static readonly HashSet<string> ContentHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Allow", "Content-Disposition", "Content-Encoding", "Content-Language", "Content-Location", "Content-MD5", "Content-Range",
        "Content-Type", "Expires", "Last-Modified",
    };

    private SandboxSettings Settings => options.Value.Sandbox;

    public async Task HandleAsync(HttpContext context)
    {
        var watch = Stopwatch.StartNew();
        var aborted = context.RequestAborted;
        var request = ReadSpec(context);
        SiteRequestRules.Check(request, Settings);
        if (context.Request.ContentLength > request.Limits.MaxBodyBytes)
        {
            throw new SandboxProblemException(SandboxErrors.BodyTooLarge);
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
        {
            bodyLimit.MaxRequestBodySize = request.Limits.MaxBodyBytes;
        }

        await cleanup.WaitAsync(aborted);
        if (await gate.RefusalAsync(aborted) is { } refusal)
        {
            throw new SandboxProblemException(refusal);
        }

        var image = await runs.InspectImageAsync(request.ProjectId, request.ImageId, aborted);
        var limits = request.Limits;
        var ticket = pool.AcquireSite(request.ProjectId, request.ImageId, request.Key, RunInvoker.WarmKey(request), limits.MemoryMb,
            limits.Instances, limits.RequestsPerInstance);
        foreach (var victim in ticket.Evicted)
        {
            await containers.RemoveAsync(victim, "evicted");
        }

        foreach (var drained in ticket.Drained)
        {
            await containers.RemoveAsync(drained, "drained");
        }

        var container = ticket.Container;
        try
        {
            if (!await ReadyAsync(ticket, request, image, aborted))
            {
                Finish(request, container, "start_failed", watch, ticket.ColdStart);
                throw new SandboxProblemException(SandboxErrors.StartFailed, "The site instance did not become ready.");
            }

            await ForwardAsync(context, request, container, ticket.ColdStart, watch);
        }
        finally
        {
            if (pool.ReleaseSite(container))
            {
                await containers.RemoveAsync(container, "drained");
            }
        }
    }

    /// <summary>Takes up to <see cref="SandboxSiteRequests.MaxDrainLines"/> buffered log lines (spec 0082, AC-12).</summary>
    public SandboxSiteLogs DrainLogs() => siteLogs.Drain(SandboxSiteRequests.MaxDrainLines);

    private static SandboxSiteRequest ReadSpec(HttpContext context)
    {
        var header = context.Request.Headers[SandboxSiteRequests.SpecHeader];
        if (header.Count != 1 || string.IsNullOrEmpty(header[0]) || header[0]!.Length > 512 * 1024)
        {
            throw new SandboxProblemException(SandboxErrors.InvalidRequest, $"Send the spec once in {SandboxSiteRequests.SpecHeader}.");
        }

        try
        {
            var json = Base64UrlDecode(header[0]!);
            return JsonSerializer.Deserialize(json, SandboxJsonContext.Default.SandboxSiteRequest)
                ?? throw new JsonException("null");
        }
        catch (Exception e) when (e is JsonException or FormatException)
        {
            throw new SandboxProblemException(SandboxErrors.InvalidRequest, $"{SandboxSiteRequests.SpecHeader} is not base64url JSON of the site request shape.");
        }
    }

    private static byte[] Base64UrlDecode(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => throw new FormatException("bad length") };
        return Convert.FromBase64String(padded);
    }

    /// <summary>
    /// Starts the instance when this request admitted it, or waits for the start another request runs. The start runs to its
    /// own end even when the request that began it goes away, since other requests may be waiting for it.
    /// </summary>
    private async Task<bool> ReadyAsync(SiteTicket ticket, SandboxSiteRequest request, Docker.ImageInspect image, CancellationToken aborted)
    {
        var container = ticket.Container;
        if (ticket.Starter)
        {
            _ = StartInstanceAsync(container, request, image);
        }

        if (container.Started.Task.IsCompleted)
        {
            return await container.Started.Task;
        }

        try
        {
            return await container.Started.Task.WaitAsync(Settings.StartTimeout + TimeSpan.FromSeconds(30), aborted);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private async Task StartInstanceAsync(RunContainer container, SandboxSiteRequest request, Docker.ImageInspect image)
    {
        var watch = Stopwatch.StartNew();
        var started = false;
        try
        {
            container.Logs = new RunLogFollower(docker, container.Name, Settings.MaxLogLineBytes, logger,
                always: line => siteLogs.Output(container, line),
                ended: () => _ = InstanceEndedAsync(container));
            started = await runs.StartAsync(container, request.ProjectId, request.ImageId, request.Limits.MemoryMb, request.Limits.Cpus,
                request.Env, image, CancellationToken.None);
            if (started && pool.SiteReady(container))
            {
                siteLogs.Started(container, watch.ElapsedMilliseconds);
            }
            else if (started)
            {
                // A purge took it out of the pool while it started and wrote its stopped line, but may have come before Docker had it.
                started = false;
                container.Logs.Dispose();
                await containers.RemoveAsync(container.Name, container.Lease);
            }
            else
            {
                container.Logs.Dispose();
                siteLogs.Stopped(container, "start_failed");
            }
        }
        catch (Exception e)
        {
            // StartAsync took the instance out and removed it, whatever went wrong; the waiting requests answer start_failed.
            container.Logs?.Dispose();
            logger.SiteStartFailed(request.ProjectId, e.GetType().Name);
        }
        finally
        {
            container.Started.TrySetResult(started);
        }
    }

    /// <summary>An instance's log ended: when the pool still holds it, it died on its own and goes now.</summary>
    private async Task InstanceEndedAsync(RunContainer container)
    {
        if (pool.TakeAll(c => ReferenceEquals(c, container)) is not [_])
        {
            return;
        }

        var reason = await DiedHowAsync(container, held: true);
        await containers.RemoveAsync(container, reason);
    }

    private async Task ForwardAsync(HttpContext context, SandboxSiteRequest request, RunContainer container, bool coldStart, Stopwatch watch)
    {
        var aborted = context.RequestAborted;
        using var message = BuildMessage(context, request, container);
        using var whole = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        whole.CancelAfter(request.Limits.MaxDurationMs);
        using var head = CancellationTokenSource.CreateLinkedTokenSource(whole.Token);
        head.CancelAfter(request.Limits.TimeoutMs);
        var client = httpClients.CreateClient(ClientName);

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, head.Token);
        }
        catch (Exception e) when (IsBodyTooLarge(e))
        {
            Finish(request, container, "body_too_large", watch, coldStart);
            throw new SandboxProblemException(SandboxErrors.BodyTooLarge);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            Finish(request, container, "cancelled", watch, coldStart);
            throw;
        }
        catch (OperationCanceledException)
        {
            Finish(request, container, "timeout", watch, coldStart);
            await ProbeAsync(container);
            throw new SandboxProblemException(SandboxErrors.Timeout, $"The instance sent no status within {request.Limits.TimeoutMs} ms.");
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            var outcome = await FailedAsync(container);
            Finish(request, container, outcome, watch, coldStart);
            throw new SandboxProblemException(outcome == "out_of_memory" ? SandboxErrors.OutOfMemory : SandboxErrors.Crashed);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            var headers = AnswerHeaders(response);
            if (status is < 200 or > 599 || headers is null)
            {
                Finish(request, container, "crashed", watch, coldStart);
                throw new SandboxProblemException(SandboxErrors.Crashed, "The instance answered a status or headers the executor does not pass on.");
            }

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = SandboxSiteRequests.StreamContentType;
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            var line = JsonSerializer.SerializeToUtf8Bytes(
                new SandboxSiteHead(status, headers, coldStart, naming.SandboxId(container.Name)), SandboxJsonContext.Default.SandboxSiteHead);
            try
            {
                // A caller that reads slowly holds the instance no longer than the request may last in all.
                await context.Response.Body.WriteAsync(line, whole.Token);
                await context.Response.Body.WriteAsync("\n"u8.ToArray(), whole.Token);
                await context.Response.Body.FlushAsync(whole.Token);
                await using var body = await response.Content.ReadAsStreamAsync(whole.Token);
                var buffer = new byte[16 * 1024];
                int read;
                while ((read = await body.ReadAsync(buffer, whole.Token)) > 0)
                {
                    await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), whole.Token);
                    await context.Response.Body.FlushAsync(whole.Token);
                }

                Finish(request, container, "ok", watch, coldStart);
            }
            catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException)
            {
                // After the head there is no problem to send: cut the connection, so orvano sees no chunked end.
                var outcome = aborted.IsCancellationRequested ? "cancelled"
                    : whole.IsCancellationRequested ? "timeout"
                    : await FailedAsync(container);
                Finish(request, container, outcome, watch, coldStart);
                context.Abort();
            }
        }
    }

    private static HttpRequestMessage BuildMessage(HttpContext context, SandboxSiteRequest request, RunContainer container)
    {
        var http = request.Request;
        var target = new Uri(
            $"http://{container.Lease!.Address}:{SandboxPolicy.AppPort}{http.Path}{(http.Query is null ? "" : "?" + http.Query)}",
            new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        var message = new HttpRequestMessage(new HttpMethod(http.Method), target) { Version = HttpVersion.Version11 };
        var hasBody = context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody ?? false;
        if (hasBody)
        {
            message.Content = new StreamContent(context.Request.Body);
            if (context.Request.ContentLength is { } length)
            {
                message.Content.Headers.ContentLength = length;
            }
        }

        var named = RunInvoker.ConnectionNamed(http.Headers.Where(h => h.Name.Equals("Connection", StringComparison.OrdinalIgnoreCase)).Select(h => h.Value));
        foreach (var header in http.Headers)
        {
            if (named.Contains(header.Name) || header.Name.Equals("Expect", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ContentHeaders.Contains(header.Name))
            {
                message.Content ??= new ByteArrayContent([]);
                message.Content.Headers.TryAddWithoutValidation(header.Name, header.Value);
            }
            else
            {
                message.Headers.TryAddWithoutValidation(header.Name, header.Value);
            }
        }

        message.Headers.Host = http.Host;
        return message;
    }

    private static List<SandboxHeader>? AnswerHeaders(HttpResponseMessage response)
    {
        var all = response.Headers.Concat(response.Content.Headers).ToList();
        if (all.Sum(h => h.Value.Count()) > InvocationRules.MaxHeaders * 2
            || all.Sum(h => h.Key.Length + h.Value.Sum(v => v.Length)) > InvocationRules.MaxHeaderBytes * 2)
        {
            return null;
        }

        var named = RunInvoker.ConnectionNamed(response.Headers.TryGetValues("Connection", out var connection) ? connection : null);
        var headers = new List<SandboxHeader>();
        foreach (var (name, values) in all)
        {
            if (InvocationRules.HopByHop.Contains(name) || named.Contains(name) || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            headers.AddRange(values.Select(v => new SandboxHeader(name, v)));
        }

        return headers;
    }

    /// <summary>
    /// After a head timeout, one probe of <c>/_orvano/ready</c> (spec 0082, AC-10): an instance that does not answer within
    /// <c>Sandbox:SiteProbeTimeout</c> (a blocked event loop) is killed and removed, failing its other requests.
    /// </summary>
    private async Task ProbeAsync(RunContainer container)
    {
        using var probe = new CancellationTokenSource(Settings.SiteProbeTimeout);
        try
        {
            if (await runs.IsReadyAsync(container.Lease!.Address, probe.Token))
            {
                return;
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
            // No answer: the instance goes.
        }

        if (pool.TakeAll(c => ReferenceEquals(c, container)) is [_])
        {
            await containers.RemoveAsync(container, "unresponsive");
        }
    }

    /// <summary>
    /// A connection to the instance failed: when the instance is no longer running it goes now, with how it died; a
    /// running instance stays and this request ends as <c>crashed</c>. Docker can show an instance as running for up to
    /// two seconds after the kernel killed it, so the state is read until it settles (<see cref="DiedAsync"/>): an instance
    /// read once as running stayed in the pool dead, and the next request joined it.
    /// </summary>
    private async Task<string> FailedAsync(RunContainer container)
    {
        string? died;
        try
        {
            died = await DiedAsync(async c => (await docker.InspectContainerAsync(container.Name, size: false, c))?.State,
                time, ContainerDeath.Settle, ContainerDeath.Poll, CancellationToken.None);
        }
        catch (Exception e) when (e is DockerException or DockerUnavailableException)
        {
            return "crashed";
        }

        if (died is null)
        {
            return "crashed";
        }

        var held = pool.TakeAll(c => ReferenceEquals(c, container)) is [_];
        var reason = held ? died : "crashed";
        if (held)
        {
            await containers.RemoveAsync(container, reason);
        }

        return reason;
    }

    /// <summary>
    /// How an instance whose connection broke ended, once Docker's state settles (<see cref="ContainerDeath.SettledAsync"/>):
    /// null while it still runs, <c>out_of_memory</c> when it was killed for its memory, else <c>crashed</c> (gone included).
    /// </summary>
    internal static async Task<string?> DiedAsync(
        Func<CancellationToken, Task<ContainerState?>> inspect, TimeProvider time, TimeSpan settle, TimeSpan poll, CancellationToken ct)
    {
        var state = await ContainerDeath.SettledAsync(inspect, time, settle, poll, ct);
        if (state is not null && !ContainerDeath.Dead(state))
        {
            return null;
        }

        return state is not null && ContainerDeath.KilledForMemory(state.OOMKilled, state.ExitCode) ? "out_of_memory" : "crashed";
    }

    private async Task<string> DiedHowAsync(RunContainer container, bool held)
    {
        try
        {
            return held && await death.OutOfMemoryAsync(container.Name, CancellationToken.None) ? "out_of_memory" : "crashed";
        }
        catch (Exception e) when (e is DockerException or DockerUnavailableException)
        {
            return "crashed";
        }
    }

    private static bool IsBodyTooLarge(Exception e)
    {
        for (Exception? at = e; at is not null; at = at.InnerException)
        {
            if (at is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge })
            {
                return true;
            }
        }

        return false;
    }

    private void Finish(SandboxSiteRequest request, RunContainer container, string outcome, Stopwatch watch, bool coldStart)
    {
        var elapsed = watch.ElapsedMilliseconds;
        metrics.SiteRequest(outcome, coldStart, elapsed);
        logger.SiteRequestFinished(request.ProjectId, container.Name, outcome, elapsed, coldStart);
    }
}
