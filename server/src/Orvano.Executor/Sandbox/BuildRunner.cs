using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Orvano.Executor.Api;
using Orvano.Executor.Docker;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Sandbox;

/// <summary>
/// One build (spec 0053, AC-5): check the spec and the source, run the build command in a hardened container on the
/// project network, stream its log as NDJSON, and commit a succeeded build to the project's image. The build
/// container is always removed.
/// </summary>
internal sealed class BuildRunner(
    DockerClient docker,
    DockerGate gate,
    StartupCleanup cleanup,
    ProjectNetworks networks,
    SandboxPolicy policy,
    SandboxContainers containers,
    Naming naming,
    BuildDiskQuota quota,
    IOptions<ExecutorSettings> options,
    TimeProvider time,
    ExecutorMetrics metrics,
    ILogger<BuildRunner> logger)
{
    public const int MaxLineBytes = 16 * 1024;
    private const int MaxSpecBytes = 64 * 1024;
    private static readonly TimeSpan KillAgainAfter = TimeSpan.FromSeconds(1);

    private readonly ConcurrentDictionary<CancellationTokenSource, string> _running = new();
    private SemaphoreSlim? _slots;

    public int Running => _running.Count;

    /// <summary>How long a build that ended waits for the caller to read the rest of its log.</summary>
    internal TimeSpan LogDeliveryLimit { get; set; } = TimeSpan.FromMinutes(2);

    private BuildSettings Settings => options.Value.Builds;

    private SemaphoreSlim Slots => LazyInitializer.EnsureInitialized(ref _slots, () => new SemaphoreSlim(Settings.MaxConcurrent));

    /// <summary>
    /// Stops every build of a project (a purge), one that has no container yet included. A build stopped while it is
    /// committed removes its image itself, so a purge that lists the images after this call misses none.
    /// </summary>
    public void CancelProject(string projectId)
    {
        foreach (var (kill, _) in _running.Where(r => r.Value == projectId))
        {
            try
            {
                kill.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The build just ended.
            }
        }
    }

    public async Task RunAsync(HttpContext context)
    {
        var aborted = context.RequestAborted;
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = (Settings.MaxSourceMb + 1L) * 1024 * 1024;
        }

        var boundary = Boundary(context.Request.ContentType);
        var reader = new MultipartReader(boundary, context.Request.Body) { HeadersLengthLimit = 16 * 1024 };
        var spec = await ReadSpecAsync(reader, aborted);

        await cleanup.WaitAsync(aborted);
        if (await gate.RefusalAsync(aborted) is { } refusal)
        {
            throw new SandboxProblemException(refusal);
        }

        if (!Slots.Wait(0, aborted))
        {
            throw new SandboxProblemException(SandboxErrors.Busy, "Every build slot is in use.");
        }

        var name = naming.Build(spec.BuildId);
        var watch = Stopwatch.StartNew();
        AddressLease? lease = null;
        string? sourcePath = null;
        var created = false;
        var removed = false;
        using var kill = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        _running[kill] = spec.ProjectId;
        try
        {
            if (!await containers.SettleAsync(name, aborted))
            {
                throw new SandboxProblemException(SandboxErrors.DockerUnavailable, "An earlier container of this build could not be removed yet.");
            }

            if (await docker.InspectContainerAsync(name, size: false, aborted) is not null
                || await docker.InspectImageAsync(naming.Image(spec.ProjectId, spec.BuildId), aborted) is not null)
            {
                throw new SandboxProblemException(SandboxErrors.BuildExists);
            }

            sourcePath = Path.Combine(Path.GetTempPath(), $"orvano-build-{Guid.NewGuid():N}.tar");
            await ReadSourceAsync(reader, sourcePath, aborted);
            var baseImage = await BaseImageAsync(spec.BaseImage, aborted);

            var limits = Limits(spec.Limits);
            var (network, leased) = await networks.LeaseAsync(spec.ProjectId, SandboxKind.Build, name, aborted);
            lease = leased;
            var plan = new ContainerPlan
            {
                Kind = SandboxKind.Build,
                Name = name,
                ProjectId = spec.ProjectId,
                Image = spec.BaseImage,
                Network = network.Name,
                Address = lease.Address,
                ProxyAddress = network.ExecutorAddress,
                MemoryMb = limits.MemoryMb,
                Cpus = limits.Cpus,
                Cmd = spec.Command,
            };
            await quota.CreateAsync(held => docker.CreateContainerAsync(name, policy.Container(plan with { DiskQuota = held }), aborted), aborted);
            created = true;
            await using (var tar = File.OpenRead(sourcePath))
            {
                await docker.PutArchiveAsync(name, "/", tar, aborted);
            }

            File.Delete(sourcePath);
            sourcePath = null;

            var finish = await StreamAsync(context, spec, name, baseImage, limits.Timeout, watch, kill);
            _running.TryRemove(kill, out _);

            // The build container is gone before the result line goes out, so a caller acting on the result never finds
            // it, or anything the build left running in it (spec 0053, AC-5: the build container is always removed).
            removed = true;
            await containers.RemoveAsync(name, lease);
            if (finish is not null)
            {
                await finish();
            }
        }
        catch (DiskQuotaUnavailableException)
        {
            throw new SandboxProblemException(SandboxErrors.DiskQuotaUnavailable);
        }
        catch (DockerUnavailableException e)
        {
            logger.DockerUnreachable(e.Message);
            gate.Invalidate();
            throw new SandboxProblemException(SandboxErrors.DockerUnavailable);
        }
        finally
        {
            _running.TryRemove(kill, out _);
            if (!removed && (created || lease is not null))
            {
                await containers.RemoveAsync(name, lease);
            }

            if (sourcePath is not null)
            {
                File.Delete(sourcePath);
            }

            Slots.Release();
        }
    }

    /// <summary>
    /// Starts the build container and streams its log, then answers how to write the result line (null when the caller
    /// left), which <see cref="RunAsync"/> writes only after the container is removed.
    /// </summary>
    private async Task<Func<Task>?> StreamAsync(HttpContext context, SandboxBuildRequest spec, string name, ImageInspect baseImage,
        TimeSpan timeout, Stopwatch watch, CancellationTokenSource kill)
    {
        var response = context.Response;
        response.StatusCode = 200;
        response.ContentType = "application/x-ndjson";
        var writer = new LineWriter(response.Body);

        try
        {
            await docker.StartAsync(name, kill.Token);
        }
        catch (DockerException e)
        {
            logger.BuildStartFailed(name, spec.ProjectId, e.Message);
            return Finish(writer, spec, "start_failed", null, null, null, watch);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            // The project was purged before the build started.
            return Finish(writer, spec, "cancelled", null, null, null, watch);
        }

        // The caller learns the build was accepted before any log line (spec 0055, AC-16).
        await writer.WriteAsync(new SandboxBuildLine(SandboxBuildLine.StartedType), CancellationToken.None);

        var reason = (string?)null;
        using var deadline = new CancellationTokenSource(timeout);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(kill.Token, deadline.Token);
        using var ended = new CancellationTokenSource();
        var killed = stop.Token.Register(() => _ = KillAsync(name, ended.Token));

        using var delivery = new CancellationTokenSource();
        var logs = PumpLogsAsync(name, writer, delivery.Token);
        var disk = WatchDiskAsync(name, () => reason ??= "disk_limit", kill, stop.Token);
        long exitCode;
        try
        {
            exitCode = await docker.WaitAsync(name, CancellationToken.None);
        }
        finally
        {
            await killed.DisposeAsync();
            await ended.CancelAsync();
            await stop.CancelAsync();
        }

        // Read now: the clock runs on while the caller reads the rest of the log.
        var late = deadline.IsCancellationRequested;
        delivery.CancelAfter(LogDeliveryLimit);
        await logs;
        var unread = delivery.IsCancellationRequested;
        await disk;
        if (unread)
        {
            // A caller that stopped reading holds the build slot no longer, and is not told a result with half a log.
            context.Abort();
        }

        if (reason is null && late)
        {
            reason = "timeout";
        }

        if (context.RequestAborted.IsCancellationRequested || unread)
        {
            logger.BuildCancelled(name, spec.ProjectId);
            metrics.Build("cancelled");
            return null;
        }

        if (reason is null && kill.IsCancellationRequested)
        {
            reason = "cancelled";
        }

        var inspect = await docker.InspectContainerAsync(name, size: true, CancellationToken.None);
        // Docker does not always flag the out of memory kill (ContainerDeath), so a SIGKILL exit counts too: every kill of
        // the executor's own (timeout, cancel, disk limit) has set its reason by now.
        if (reason is null && ContainerDeath.KilledForMemory(inspect?.State?.OOMKilled == true, exitCode))
        {
            reason = "out_of_memory";
        }

        // A write past the cap may have failed inside the build (the file size limit, or Docker's own), so a build that ended
        // on an error with its disk full is over the limit too (spec 0101, AC-5). Docker's limit stops a little short of it.
        var maxDisk = Settings.MaxDiskMb * 1024L * 1024;
        if (reason is null && (inspect?.SizeRw ?? 0) > (exitCode == 0 ? maxDisk : maxDisk / 100 * 98))
        {
            reason = "disk_limit";
        }

        if (reason is null && exitCode != 0)
        {
            return Finish(writer, spec, "exit_code", exitCode, null, baseImage.Id, watch);
        }

        if (reason is not null)
        {
            return Finish(writer, spec, reason, null, null, baseImage.Id, watch);
        }

        var commit = new CommitBody
        {
            User = SandboxPolicy.User,
            WorkingDir = "/workspace",
            Entrypoint = [""],
            Cmd = [.. spec.StartCommand],
            Env = CommitEnv(baseImage.Config?.Env, inspect?.Config?.Env),
            Labels = naming.Labels("image", spec.ProjectId),
        };
        var imageId = await docker.CommitAsync(name, naming.ImageRepo(spec.ProjectId), spec.BuildId, commit, CancellationToken.None);
        if (kill.IsCancellationRequested)
        {
            // Stopped while Docker committed it: a purge has listed the project's images by now, and nobody waits for this one.
            await docker.RemoveImageAsync(naming.Image(spec.ProjectId, spec.BuildId), CancellationToken.None);
            if (context.RequestAborted.IsCancellationRequested)
            {
                logger.BuildCancelled(name, spec.ProjectId);
                metrics.Build("cancelled");
                return null;
            }

            return Finish(writer, spec, "cancelled", null, null, baseImage.Id, watch);
        }

        return Finish(writer, spec, null, null, imageId, baseImage.Id, watch);
    }

    /// <summary>Kills the build, again and again until it <paramref name="ended"/>: nothing else ends the wait for it.</summary>
    private async Task KillAsync(string name, CancellationToken ended)
    {
        try
        {
            while (!ended.IsCancellationRequested)
            {
                try
                {
                    await docker.KillAsync(name, ended);
                }
                catch (Exception e) when (e is DockerException or DockerUnavailableException)
                {
                    logger.BuildKillFailed(name, e.Message);
                }

                await Task.Delay(KillAgainAfter, ended);
            }
        }
        catch (OperationCanceledException)
        {
            // The build ended.
        }
    }

    /// <summary>
    /// The image's variables: the base image's own, and every variable only the build set (the proxy, <c>HOME</c>,
    /// <c>ORVANO_SANDBOX</c>, any later build variable) named with an empty value. Docker's commit keeps each variable
    /// of the container that the commit does not name, so naming them is the only way to leave none behind.
    /// </summary>
    internal static List<string> CommitEnv(IReadOnlyList<string>? baseEnv, IReadOnlyList<string>? containerEnv)
    {
        static string Name(string entry) => entry.Split('=', 2)[0];
        var result = new List<string>(baseEnv ?? []);
        var names = result.Select(Name).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in containerEnv ?? [])
        {
            if (names.Add(Name(entry)))
            {
                result.Add(Name(entry) + "=");
            }
        }

        return result;
    }

    /// <summary>The result line's writer, its duration taken now, when the build ended.</summary>
    private Func<Task> Finish(LineWriter writer, SandboxBuildRequest spec, string? reason, long? exitCode, string? imageId,
        string? baseImageId, Stopwatch watch)
    {
        var durationMs = watch.ElapsedMilliseconds;
        return () => WriteResultAsync(writer, spec, reason, exitCode, imageId, baseImageId, durationMs);
    }

    private async Task WriteResultAsync(LineWriter writer, SandboxBuildRequest spec, string? reason, long? exitCode, string? imageId,
        string? baseImageId, long durationMs)
    {
        var line = new SandboxBuildLine("result",
            Status: imageId is null ? "failed" : "succeeded",
            Reason: reason,
            ExitCode: exitCode,
            ImageId: imageId,
            DurationMs: durationMs,
            BaseImageId: baseImageId);
        await writer.WriteAsync(line, CancellationToken.None);
        metrics.Build(imageId is null ? reason ?? "failed" : "succeeded");
        logger.BuildFinished(
            spec.BuildId, spec.ProjectId, imageId is null ? $"failed ({reason})" : "succeeded", durationMs);
    }

    /// <summary>
    /// Reads Docker's multiplexed log stream and writes it as log lines, within the line and total caps. Docker is read
    /// at full speed into a queue and the queue is written to the caller apart: a follower that falls behind json-file's
    /// rotation loses what rotates away (Docker 29 ends the follow), so a slow caller must never slow the read.
    /// The queue holds serialized lines and never more than <c>Builds:MaxLogBytes</c> of log text.
    /// </summary>
    private async Task PumpLogsAsync(string name, LineWriter writer, CancellationToken ct)
    {
        var queue = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var send = SendLogsAsync(queue.Reader, writer, ct);
        try
        {
            await ReadLogsAsync(name, queue.Writer, ct);
        }
        finally
        {
            queue.Writer.TryComplete();
            await send;
        }
    }

    private async Task ReadLogsAsync(string name, ChannelWriter<byte[]> queue, CancellationToken ct)
    {
        var budget = (long)Settings.MaxLogBytes;
        var truncated = false;
        var pending = new Dictionary<string, List<byte>> { ["stdout"] = [], ["stderr"] = [] };

        void Emit(string stream, List<byte> bytes)
        {
            var count = Math.Min(bytes.Count, MaxLineBytes);
            if (truncated)
            {
                return;
            }

            // A line costs its newline too, so endless empty lines still reach the cap.
            budget -= count + 1;
            if (budget < 0)
            {
                truncated = true;
                queue.TryWrite(LineWriter.Serialize(new SandboxBuildLine("log", Stream: "system", Line: "log truncated")));
                return;
            }

            var text = Encoding.UTF8.GetString(bytes.GetRange(0, count).ToArray()).TrimEnd('\r');
            queue.TryWrite(LineWriter.Serialize(new SandboxBuildLine("log", Stream: stream, Line: text)));
        }

        try
        {
            await using var stream = await docker.FollowLogsAsync(name, ct);
            var header = new byte[8];
            while (await ReadExactAsync(stream, header, ct))
            {
                var kind = header[0] == 2 ? "stderr" : "stdout";
                var size = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
                var payload = new byte[size];
                if (!await ReadExactAsync(stream, payload, ct))
                {
                    break;
                }

                var buffer = pending[kind];
                foreach (var b in payload)
                {
                    if (b == (byte)'\n')
                    {
                        Emit(kind, buffer);
                        buffer.Clear();
                    }
                    else if (buffer.Count < MaxLineBytes)
                    {
                        buffer.Add(b);
                    }
                }
            }

            foreach (var (kind, buffer) in pending.Where(p => p.Value.Count > 0))
            {
                Emit(kind, buffer);
            }
        }
        catch (Exception e) when (e is IOException or DockerException or DockerUnavailableException or OperationCanceledException)
        {
            logger.BuildLogEnded(name, e.Message);
        }
    }

    // Writes the queued lines, flushing whenever the queue is empty, so a quiet build's lines still arrive at once.
    private static async Task SendLogsAsync(ChannelReader<byte[]> queue, LineWriter writer, CancellationToken ct)
    {
        while (await queue.WaitToReadAsync(CancellationToken.None))
        {
            while (queue.TryRead(out var line))
            {
                await writer.WriteRawAsync(line, ct);
            }

            await writer.FlushAsync(ct);
        }
    }

    private async Task WatchDiskAsync(string name, Func<string> overLimit, CancellationTokenSource kill, CancellationToken stop)
    {
        var max = Settings.MaxDiskMb * 1024L * 1024;
        try
        {
            var watch = new DiskWatch(max, Settings.DiskCheckInterval, DiskWatch.FreeSpace(), time);
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(DiskWatch.Tick, stop);
                var free = DiskWatch.FreeSpace();
                if (!watch.IsDue(free))
                {
                    continue;
                }

                var inspect = await docker.InspectContainerAsync(name, size: true, stop);
                watch.Measured(inspect?.SizeRw ?? 0, free);
                if (inspect?.SizeRw > max)
                {
                    overLimit();
                    await kill.CancelAsync();
                    return;
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or DockerException or DockerUnavailableException)
        {
            // The build ended, or Docker failed; the wait reports the outcome.
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0)
            {
                return false;
            }

            read += n;
        }

        return true;
    }

    private async Task<SandboxBuildRequest> ReadSpecAsync(MultipartReader reader, CancellationToken ct)
    {
        var section = await reader.ReadNextSectionAsync(ct);
        if (section is null || PartName(section) != "spec")
        {
            throw Invalid("the first part must be spec");
        }

        using var buffer = new MemoryStream();
        await CopyCappedAsync(section.Body, buffer, MaxSpecBytes, ct);
        SandboxBuildRequest? spec;
        try
        {
            spec = JsonSerializer.Deserialize(buffer.ToArray(), SandboxJsonContext.Default.SandboxBuildRequest);
        }
        catch (JsonException)
        {
            throw Invalid("spec is not valid JSON of the build shape");
        }

        if (spec is null || !SandboxNames.IsProjectId(spec.ProjectId))
        {
            throw Invalid("spec.project_id is not a project ID");
        }

        if (!SandboxNames.IsBuildId(spec.BuildId))
        {
            throw Invalid("spec.build_id must be 1 to 64 characters of a to z, 0 to 9 and _");
        }

        if (!CommandIsValid(spec.Command) || !CommandIsValid(spec.StartCommand))
        {
            throw Invalid("spec.command and spec.start_command must be 1 to 256 arguments of at most 4096 characters, no NUL");
        }

        if (!ImageReference.IsValid(spec.BaseImage) || !Settings.BaseImageList.Contains(spec.BaseImage, StringComparer.Ordinal))
        {
            throw new SandboxProblemException(SandboxErrors.BaseImageNotAllowed);
        }

        _ = Limits(spec.Limits);
        return spec;
    }

    private async Task ReadSourceAsync(MultipartReader reader, string path, CancellationToken ct)
    {
        var section = await reader.ReadNextSectionAsync(ct);
        if (section is null || PartName(section) != "source")
        {
            throw Invalid("the second part must be source");
        }

        try
        {
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
            await SourceArchive.RewriteAsync(section.Body, output, Settings.MaxSourceMb * 1024L * 1024, Settings.MaxSourceEntries, ct);
        }
        catch (SourceInvalidException e)
        {
            throw new SandboxProblemException(SandboxErrors.SourceInvalid, $"The source archive is not valid: {e.Message}.");
        }
        catch (Exception e) when (e is SourceTooLargeException or BadHttpRequestException { StatusCode: 413 })
        {
            throw new SandboxProblemException(SandboxErrors.SourceTooLarge);
        }
    }

    private async Task<ImageInspect> BaseImageAsync(string reference, CancellationToken ct)
    {
        var image = await docker.InspectImageAsync(reference, ct);
        if (image is null)
        {
            // A missing base image is pulled once; a failed pull is retryable (spec 0055, AC-16), so the caller waits and
            // tries again rather than failing the build.
            try
            {
                await docker.PullAsync(reference, ct);
            }
            catch (DockerException e)
            {
                logger.BaseImagePullFailed(reference, e.Message);
                throw new SandboxProblemException(SandboxErrors.BaseImageUnavailable, $"Could not pull the base image {reference}.");
            }

            image = await docker.InspectImageAsync(reference, ct);
        }

        if (image is null || image.Config?.Volumes is { Count: > 0 })
        {
            throw new SandboxProblemException(SandboxErrors.BaseImageNotAllowed,
                "The base image is missing or declares a VOLUME, which the sandbox does not allow.");
        }

        return image;
    }

    private (int MemoryMb, double Cpus, TimeSpan Timeout) Limits(SandboxBuildLimits? limits)
    {
        var s = Settings;
        var memory = limits?.MemoryMb ?? s.MemoryMb;
        var cpus = limits?.Cpus ?? s.Cpus;
        var timeout = limits?.TimeoutMs is { } ms ? TimeSpan.FromMilliseconds(ms) : s.Timeout;
        if (memory < 64 || memory > s.MaxMemoryMb)
        {
            throw new SandboxProblemException(SandboxErrors.LimitOutOfRange, $"limits.memory_mb must be from 64 to {s.MaxMemoryMb}");
        }

        if (double.IsNaN(cpus) || cpus < 0.1 || cpus > s.MaxCpus)
        {
            throw new SandboxProblemException(SandboxErrors.LimitOutOfRange, $"limits.cpus must be from 0.1 to {s.MaxCpus}");
        }

        if (timeout < TimeSpan.FromSeconds(1) || timeout > s.MaxTimeout)
        {
            throw new SandboxProblemException(SandboxErrors.LimitOutOfRange,
                $"limits.timeout_ms must be from 1000 to {(long)s.MaxTimeout.TotalMilliseconds}");
        }

        return (memory, cpus, timeout);
    }

    private static bool CommandIsValid(IReadOnlyList<string>? command) =>
        command is { Count: > 0 and <= 256 } && command.All(a => a is not null && a.Length <= 4096 && !a.Contains('\0'));

    private static string Boundary(string? contentType)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var media) || !media.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            throw Invalid("the body must be multipart/form-data with a spec part and a source part");
        }

        var boundary = HeaderUtilities.RemoveQuotes(media.Boundary).Value;
        if (string.IsNullOrEmpty(boundary) || boundary.Length > 70)
        {
            throw Invalid("the multipart boundary is missing or too long");
        }

        return boundary;
    }

    private static string? PartName(MultipartSection section) =>
        ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
            ? HeaderUtilities.RemoveQuotes(disposition.Name).Value
            : null;

    private static async Task CopyCappedAsync(Stream source, Stream target, int max, CancellationToken ct)
    {
        var buffer = new byte[8192];
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            if (target.Length + read > max)
            {
                throw Invalid("spec is larger than 64 KiB");
            }

            await target.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }

    private static SandboxProblemException Invalid(string detail) => new(SandboxErrors.InvalidRequest, detail);

    /// <summary>Writes NDJSON lines, flushing each unless told to wait. Only the log pump writes until it ends, then the result.</summary>
    private sealed class LineWriter(Stream body)
    {
        /// <summary>One NDJSON line: the JSON and its newline.</summary>
        public static byte[] Serialize(SandboxBuildLine line)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(line, SandboxJsonContext.Default.SandboxBuildLine);
            var bytes = new byte[json.Length + 1];
            json.CopyTo(bytes, 0);
            bytes[^1] = (byte)'\n';
            return bytes;
        }

        public async Task WriteAsync(SandboxBuildLine line, CancellationToken ct, bool flush = true)
        {
            var bytes = Serialize(line);
            await GuardAsync(async () =>
            {
                await body.WriteAsync(bytes, ct);
                if (flush)
                {
                    await body.FlushAsync(ct);
                }
            });
        }

        /// <summary>Writes a line <see cref="Serialize"/> made, without a flush.</summary>
        public Task WriteRawAsync(byte[] line, CancellationToken ct) => GuardAsync(async () => await body.WriteAsync(line, ct));

        public Task FlushAsync(CancellationToken ct) => GuardAsync(() => body.FlushAsync(ct));

        private static async Task GuardAsync(Func<Task> write)
        {
            try
            {
                await write();
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The caller went away; the build is killed by the abort token.
            }
        }
    }
}
