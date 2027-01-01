using System.Diagnostics;
using System.Globalization;
using System.Net;

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Orvano.Executor.Api;
using Orvano.Executor.Docker;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Sandbox;

/// <summary>
/// One invocation (spec 0053, AC-6): check the input, find or start a container, forward the request with the timeout,
/// read the answer up to the caps, and either put the container back warm or remove it.
/// </summary>
internal sealed class RunInvoker(
    DockerClient docker,
    DockerGate gate,
    StartupCleanup cleanup,
    RunPool pool,
    ProjectNetworks networks,
    SandboxPolicy policy,
    SandboxContainers containers,
    ContainerDeath death,
    Naming naming,
    IHttpClientFactory httpClients,
    IOptions<ExecutorSettings> options,
    ExecutorMetrics metrics,
    ILogger<RunInvoker> logger)
{
    /// <summary>The named client that talks to function containers directly, never through a proxy.</summary>
    public const string ClientName = "sandbox";

    private static readonly byte[] WarmSecret = RandomNumberGenerator.GetBytes(32);
    private static readonly TimeSpan ReadyPoll = TimeSpan.FromMilliseconds(100);

    private SandboxSettings Settings => options.Value.Sandbox;

    /// <summary>
    /// The primary handler of <see cref="ClientName"/>: one request per connection, at most 64 KiB of answer headers, and
    /// what a caller leaves unread of an answer is never read: its connection ends instead.
    /// </summary>
    public static SocketsHttpHandler Handler() => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(2),
        MaxResponseHeadersLength = 64,
        MaxResponseDrainSize = 0,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.Zero,
    };

    public async Task<SandboxInvocationResult> InvokeAsync(SandboxInvocationRequest request, CancellationToken aborted)
    {
        var watch = Stopwatch.StartNew();
        InvocationRules.Check(request, Settings);
        var body = DecodeBody(request.Request.BodyBase64);

        await cleanup.WaitAsync(aborted);
        if (await gate.RefusalAsync(aborted) is { } refusal)
        {
            throw new SandboxProblemException(refusal);
        }

        var image = await InspectImageAsync(request.ProjectId, request.ImageId, aborted);
        var warmKey = WarmKey(request);
        var ticket = pool.Acquire(request.ProjectId, request.ImageId, warmKey, request.Limits.MemoryMb, request.Limits.Concurrency);
        foreach (var victim in ticket.Evicted)
        {
            await containers.RemoveAsync(victim, "evicted");
        }

        var container = ticket.Container;

        // Spec 0062, AC-12: the call's own markers, unknown to anything but the shim, and its capture.
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var capture = new CallLogCapture(nonce, Settings.MaxCallLogBytes, CallLogCapture.MaxLines, keepStartup: !ticket.Warm);
        container.Logs ??= new RunLogFollower(docker, container.Name, Settings.MaxLogLineBytes, logger);
        container.Logs.Begin(capture);
        if (ticket.Warm)
        {
            container.Logs.Start();
        }
        else
        {
            var started = await StartAsync(container, request.ProjectId, request.ImageId, request.Limits.MemoryMb, request.Limits.Cpus, request.Env, image, aborted);
            if (!started)
            {
                container.Logs.Start();
                var failed = Finish(request, container, SandboxOutcome.StartFailed, null, watch, coldStart: true);
                return await WithLogsAsync(failed, container, capture, kill: false);
            }
        }

        SandboxInvocationResult result;
        try
        {
            result = await ForwardAsync(request, container, body, nonce, !ticket.Warm, watch, aborted);
            result = await WithLogsAsync(result, container, capture, kill: result.Outcome != SandboxOutcome.Ok);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            // orvano went away: the call is cancelled and its container never reused.
            pool.Forget(container);
            await containers.RemoveAsync(container.Name, container.Lease);
            logger.InvocationCancelled(request.ProjectId, container.Name);
            throw;
        }

        if (result.Outcome == SandboxOutcome.Ok && pool.ReturnIdle(container))
        {
            return result;
        }

        pool.Forget(container);
        await containers.RemoveAsync(container.Name, container.Lease);
        return result;
    }

    /// <summary>The run image <paramref name="imageId"/> of <paramref name="projectId"/>, or <c>sandbox.image_not_found</c>.</summary>
    public async Task<ImageInspect> InspectImageAsync(string projectId, string imageId, CancellationToken ct)
    {
        ImageInspect? image;
        try
        {
            image = await docker.InspectImageAsync(imageId, ct);
        }
        catch (DockerUnavailableException e)
        {
            logger.DockerUnreachable(e.Message);
            gate.Invalidate();
            throw new SandboxProblemException(SandboxErrors.DockerUnavailable);
        }

        if (!ImageLookup.IsRunImage(image, naming.Instance, projectId))
        {
            throw new SandboxProblemException(SandboxErrors.ImageNotFound);
        }

        return image;
    }

    /// <summary>
    /// Creates, starts and waits for a new run container (a function's, or a site instance, spec 0082, AC-10); false when
    /// it never became ready. On false or a throw the container is out of the pool and removed.
    /// </summary>
    public async Task<bool> StartAsync(
        RunContainer container, string projectId, string imageId, int memoryMb, double cpus, IReadOnlyDictionary<string, string>? env,
        ImageInspect image, CancellationToken aborted)
    {
        try
        {
            var (network, lease) = await networks.LeaseAsync(projectId, SandboxKind.Run, container.Name, aborted);
            container.Lease = lease;
            var plan = new ContainerPlan
            {
                Kind = SandboxKind.Run,
                Name = container.Name,
                ProjectId = projectId,
                Image = imageId,
                Network = network.Name,
                Address = lease.Address,
                ProxyAddress = network.ExecutorAddress,
                MemoryMb = memoryMb,
                Cpus = cpus,
                Cmd = image.Config?.Cmd ?? [],
                Env = env,
            };
            await docker.CreateContainerAsync(container.Name, policy.Container(plan), aborted);
            await docker.StartAsync(container.Name, aborted);
            container.Logs?.Start();
            if (await WaitReadyAsync(container, lease.Address, aborted))
            {
                return true;
            }
        }
        catch (SandboxBusyException)
        {
            pool.Forget(container);
            await containers.RemoveAsync(container.Name, container.Lease);
            throw;
        }
        catch (DockerUnavailableException e)
        {
            logger.DockerUnreachable(e.Message);
            gate.Invalidate();
            pool.Forget(container);
            await containers.RemoveAsync(container.Name, container.Lease);
            throw new SandboxProblemException(SandboxErrors.DockerUnavailable);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            pool.Forget(container);
            await containers.RemoveAsync(container.Name, container.Lease);
            throw;
        }
        catch (DockerException e)
        {
            logger.RunStartRefused(projectId, e.Message);
        }

        pool.Forget(container);
        await containers.RemoveAsync(container.Name, container.Lease);
        return false;
    }

    /// <summary>
    /// Asks a container's <c>/_orvano/ready</c> once: whether it answers <c>200</c>. Only the answer's status and headers
    /// are read, never its body, whose bytes are tenant code's to choose.
    /// </summary>
    public async Task<bool> IsReadyAsync(IPAddress address, CancellationToken ct)
    {
        using var ask = new HttpRequestMessage(HttpMethod.Get, new Uri($"http://{address}:{SandboxPolicy.AppPort}/_orvano/ready"));
        ask.Headers.ConnectionClose = true;
        using var answer = await httpClients.CreateClient(ClientName).SendAsync(ask, HttpCompletionOption.ResponseHeadersRead, ct);
        return answer.StatusCode == HttpStatusCode.OK;
    }

    /// <summary>Polls the container's <c>/_orvano/ready</c> until it answers <c>200</c>, it stops, or <c>Sandbox:StartTimeout</c> passes.</summary>
    public async Task<bool> WaitReadyAsync(RunContainer container, IPAddress address, CancellationToken aborted)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        deadline.CancelAfter(Settings.StartTimeout);
        var polls = 0;
        try
        {
            while (true)
            {
                try
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(1));
                    if (await IsReadyAsync(address, attempt.Token))
                    {
                        return true;
                    }
                }
                catch (HttpRequestException)
                {
                    // Not listening yet.
                }
                catch (OperationCanceledException) when (!deadline.IsCancellationRequested)
                {
                    // That one probe took too long; try again.
                }

                if (++polls % 5 == 0)
                {
                    var inspect = await docker.InspectContainerAsync(container.Name, size: false, deadline.Token);
                    if (inspect?.State is not { Running: true })
                    {
                        return false;
                    }
                }

                await Task.Delay(ReadyPoll, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// Adds the call's log lines to <paramref name="result"/> (spec 0062, AC-12): after an <c>ok</c> answer it waits for both
    /// end markers; after any other outcome it stops the container (<paramref name="kill"/>) and reads to the end of its
    /// stream; either wait lasts at most <c>Sandbox:LogSettleTimeout</c>.
    /// </summary>
    private async Task<SandboxInvocationResult> WithLogsAsync(SandboxInvocationResult result, RunContainer container, CallLogCapture capture, bool kill)
    {
        if (kill)
        {
            try
            {
                await docker.KillAsync(container.Name, CancellationToken.None);
            }
            catch (Exception e) when (e is DockerException or DockerUnavailableException)
            {
                // Already stopped, or Docker is away: the wait below ends on time either way.
            }
        }

        var settle = Task.Delay(Settings.LogSettleTimeout);
        await (result.Outcome == SandboxOutcome.Ok
            ? Task.WhenAny(capture.Closed, capture.Ended, settle)
            : Task.WhenAny(capture.Ended, settle));
        container.Logs?.End(capture);
        var logs = capture.Result(startFailed: result.Outcome == SandboxOutcome.StartFailed);
        metrics.LogLinesDropped(logs.Dropped);
        return result with { Logs = logs.Lines, LogsDropped = logs.Dropped, LogsComplete = logs.Complete };
    }

    private async Task<SandboxInvocationResult> ForwardAsync(
        SandboxInvocationRequest request, RunContainer container, byte[]? body, string nonce, bool coldStart, Stopwatch watch, CancellationToken aborted)
    {
        var address = container.Lease!.Address;
        var http = request.Request;
        var target = $"http://{address}:{SandboxPolicy.AppPort}{http.Path}{(string.IsNullOrEmpty(http.Query) ? "" : "?" + http.Query)}";
        using var message = new HttpRequestMessage(new HttpMethod(http.Method), target);
        if (body is not null)
        {
            message.Content = new ByteArrayContent(body);
        }

        var named = ConnectionNamed(http.Headers?.Where(h => h.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)).Select(h => h.Value));
        foreach (var (name, value) in http.Headers ?? new Dictionary<string, string>())
        {
            if (InvocationRules.HopByHop.Contains(name) || named.Contains(name) || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!message.Headers.TryAddWithoutValidation(name, value))
            {
                message.Content ??= new ByteArrayContent([]);
                message.Content.Headers.TryAddWithoutValidation(name, value);
            }
        }

        message.Headers.Host = "sandbox";
        message.Headers.ConnectionClose = true;
        message.Headers.TryAddWithoutValidation(SandboxCallMarkers.Header, nonce);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        timeout.CancelAfter(request.Limits.TimeoutMs);
        var client = httpClients.CreateClient(ClientName);
        try
        {
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            if (status is < 200 or > 599)
            {
                return Finish(request, container, SandboxOutcome.Crashed, null, watch, coldStart);
            }

            var headers = AnswerHeaders(response);
            if (headers is null)
            {
                return Finish(request, container, SandboxOutcome.ResponseTooLarge, null, watch, coldStart);
            }

            var answer = await ReadCappedAsync(response.Content, Settings.MaxBodyBytes, timeout.Token);
            if (answer is null)
            {
                return Finish(request, container, SandboxOutcome.ResponseTooLarge, null, watch, coldStart);
            }

            return Finish(request, container, SandboxOutcome.Ok, (status, headers, answer), watch, coldStart);
        }
        catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
        {
            return Finish(request, container, SandboxOutcome.Timeout, null, watch, coldStart);
        }
        catch (HttpRequestException)
        {
            return Finish(request, container, await DiedHowAsync(container), null, watch, coldStart);
        }
        catch (IOException)
        {
            return Finish(request, container, await DiedHowAsync(container), null, watch, coldStart);
        }
    }

    /// <summary>
    /// How a container whose connection failed died: <c>out_of_memory</c> when it was killed for its memory
    /// (<see cref="ContainerDeath"/>, which Docker does not always flag), else <c>crashed</c>. The executor has not killed
    /// it yet (<see cref="WithLogsAsync"/> does, after this); a purge's force remove is a SIGKILL too, but a purge takes
    /// the container out of the pool first (<see cref="RunPool.TakeAll"/>), so a container the pool no longer holds
    /// ended as <c>crashed</c>.
    /// </summary>
    private async Task<SandboxOutcome> DiedHowAsync(RunContainer container)
    {
        try
        {
            var outOfMemory = await death.OutOfMemoryAsync(container.Name, CancellationToken.None);
            return outOfMemory && pool.Holds(container) ? SandboxOutcome.OutOfMemory : SandboxOutcome.Crashed;
        }
        catch (Exception e) when (e is DockerException or DockerUnavailableException)
        {
            // The outcome stays crashed.
            return SandboxOutcome.Crashed;
        }
    }

    private SandboxInvocationResult Finish(
        SandboxInvocationRequest request, RunContainer container, SandboxOutcome outcome,
        (int Status, Dictionary<string, string> Headers, byte[] Body)? answer, Stopwatch watch, bool coldStart)
    {
        var elapsed = watch.ElapsedMilliseconds;
        var name = OutcomeName(outcome);
        metrics.Invocation(name, coldStart, elapsed);
        logger.InvocationFinished(
            request.ProjectId, container.Name, name, elapsed, coldStart);
        return new SandboxInvocationResult(
            outcome,
            answer?.Status,
            answer?.Headers,
            answer is { } a ? Convert.ToBase64String(a.Body) : null,
            elapsed,
            coldStart,
            naming.SandboxId(container.Name));
    }

    public static string OutcomeName(SandboxOutcome outcome) => outcome switch
    {
        SandboxOutcome.Ok => "ok",
        SandboxOutcome.Timeout => "timeout",
        SandboxOutcome.OutOfMemory => "out_of_memory",
        SandboxOutcome.Crashed => "crashed",
        SandboxOutcome.StartFailed => "start_failed",
        SandboxOutcome.ResponseTooLarge => "response_too_large",
        _ => "unknown",
    };

    internal static Dictionary<string, string>? AnswerHeaders(HttpResponseMessage response)
    {
        var all = response.Headers.Concat(response.Content.Headers).ToList();
        if (all.Sum(h => h.Value.Count()) > InvocationRules.MaxHeaders
            || all.Sum(h => h.Key.Length + h.Value.Sum(v => v.Length)) > InvocationRules.MaxHeaderBytes)
        {
            return null;
        }

        var named = ConnectionNamed(response.Headers.TryGetValues("Connection", out var connection) ? connection : null);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in all)
        {
            if (InvocationRules.HopByHop.Contains(name) || named.Contains(name) || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Spec 0083, AC-10: cookies cannot be joined with a comma (an Expires date holds one), so the values of a
            // repeated Set-Cookie stay apart, one per line; no header value can hold a line break.
            headers[name] = string.Join(string.Equals(name, "Set-Cookie", StringComparison.OrdinalIgnoreCase) ? "\n" : ", ", values);
        }

        return headers;
    }

    public static HashSet<string> ConnectionNamed(IEnumerable<string>? values) =>
        new((values ?? []).SelectMany(v => v.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)),
            StringComparer.OrdinalIgnoreCase);

    private static async Task<byte[]?> ReadCappedAsync(HttpContent content, int max, CancellationToken ct)
    {
        if (content.Headers.ContentLength > max)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private byte[]? DecodeBody(string? base64)
    {
        if (base64 is null)
        {
            return null;
        }

        var bytes = new byte[(base64.Length * 3 / 4) + 3];
        if (!Convert.TryFromBase64String(base64, bytes, out var written))
        {
            throw new SandboxProblemException(SandboxErrors.InvalidRequest, "request.body_base64 is not valid base64");
        }

        if (written > Settings.MaxBodyBytes)
        {
            throw new SandboxProblemException(SandboxErrors.BodyTooLarge);
        }

        return bytes[..written];
    }

    /// <summary>The warm key: an HMAC under a key made at start, over the length prefixed fields (spec 0053, Value sourcing).</summary>
    public static string WarmKey(SandboxInvocationRequest request) =>
        WarmHash(
            [request.ProjectId, request.ImageId, request.Key, request.Limits.MemoryMb.ToString(CultureInfo.InvariantCulture),
                request.Limits.Cpus.ToString("R", CultureInfo.InvariantCulture)],
            request.Env);

    /// <summary>
    /// A site request's warm key (spec 0082, AC-9): the same HMAC over <c>site</c>, the project, image, key, memory, CPUs,
    /// <c>requests_per_instance</c> and the env, so it never equals a function's.
    /// </summary>
    public static string WarmKey(SandboxSiteRequest request) =>
        WarmHash(
            ["site", request.ProjectId, request.ImageId, request.Key, request.Limits.MemoryMb.ToString(CultureInfo.InvariantCulture),
                request.Limits.Cpus.ToString("R", CultureInfo.InvariantCulture),
                request.Limits.RequestsPerInstance.ToString(CultureInfo.InvariantCulture)],
            request.Env);

    private static string WarmHash(IEnumerable<string> fields, IReadOnlyDictionary<string, string>? env)
    {
        var text = new StringBuilder();
        void Field(string value) => text.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        foreach (var field in fields)
        {
            Field(field);
        }

        foreach (var (name, value) in (env ?? new Dictionary<string, string>()).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            Field(name);
            Field(value);
        }

        return Convert.ToHexStringLower(HMACSHA256.HashData(WarmSecret, Encoding.UTF8.GetBytes(text.ToString())));
    }
}
