using Microsoft.Extensions.Options;
using Orvano.Executor.Docker;
using Orvano.Wire.Errors;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Sandbox;

/// <summary>
/// Whether builds and invocations may run (spec 0053, AC-10 and AC-12): Docker reachable through the proxy, an engine
/// of 25.0.5 or newer that speaks API 1.44, and the configured runtime installed. Never falls back to another runtime.
/// The answer is kept for a few seconds so every call does not ask Docker twice.
/// </summary>
internal sealed class DockerGate(DockerClient docker, IOptions<ExecutorSettings> options, TimeProvider time, ILogger<DockerGate> logger) : IDisposable
{
    private static readonly Version MinimumEngine = new(25, 0, 5);
    private static readonly Version PinnedApi = new(1, 44);
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _refresh = new(1, 1);
    private (SandboxDockerStatus Docker, SandboxRuntimeStatus Runtime, DateTimeOffset At)? _cached;

    public void Dispose() => _refresh.Dispose();

    public async Task<(SandboxDockerStatus Docker, SandboxRuntimeStatus Runtime)> CheckAsync(CancellationToken ct)
    {
        if (_cached is { } c && time.GetUtcNow() - c.At < CacheFor)
        {
            return (c.Docker, c.Runtime);
        }

        await _refresh.WaitAsync(ct);
        try
        {
            if (_cached is { } again && time.GetUtcNow() - again.At < CacheFor)
            {
                return (again.Docker, again.Runtime);
            }

            var runtimeName = options.Value.Sandbox.Runtime;
            SandboxDockerStatus dockerStatus;
            SandboxRuntimeStatus runtime;
            try
            {
                var version = await docker.VersionAsync(ct);
                var info = await docker.InfoAsync(ct);
                var supported = IsSupported(version.Version, version.ApiVersion, version.MinAPIVersion);
                dockerStatus = new SandboxDockerStatus(true, supported, version.Version, version.ApiVersion);
                runtime = new SandboxRuntimeStatus(runtimeName, info.Runtimes?.ContainsKey(runtimeName) == true);
            }
            catch (Exception e) when (e is DockerUnavailableException or DockerException or System.Text.Json.JsonException)
            {
                logger.DockerUnreachable(e.Message);
                dockerStatus = new SandboxDockerStatus(false, false, null, null);
                runtime = new SandboxRuntimeStatus(runtimeName, false);
            }

            _cached = (dockerStatus, runtime, time.GetUtcNow());
            return (dockerStatus, runtime);
        }
        finally
        {
            _refresh.Release();
        }
    }

    /// <summary>The error a build or invocation answers with now, or null when it may run.</summary>
    public async Task<ErrorDefinition?> RefusalAsync(CancellationToken ct)
    {
        var (dockerStatus, runtime) = await CheckAsync(ct);
        if (!dockerStatus.Reachable)
        {
            return SandboxErrors.DockerUnavailable;
        }

        if (!dockerStatus.Supported)
        {
            return SandboxErrors.DockerTooOld;
        }

        return runtime.Available ? null : SandboxErrors.RuntimeUnavailable;
    }

    /// <summary>Forgets the cached answer, after Docker failed a call.</summary>
    public void Invalidate() => _cached = null;

    public static bool IsSupported(string? engine, string? api, string? minApi)
    {
        var engineVersion = ParseVersion(engine);
        var apiVersion = ParseVersion(api);
        var minApiVersion = ParseVersion(minApi) ?? new Version(1, 12);
        return engineVersion is not null && engineVersion >= MinimumEngine
            && apiVersion is not null && apiVersion >= PinnedApi && minApiVersion <= PinnedApi;
    }

    private static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        // Engine versions carry suffixes such as 28.0.4+azure-1 or 25.0.5-ce.
        var core = new string(text.TakeWhile(ch => char.IsAsciiDigit(ch) || ch == '.').ToArray()).TrimEnd('.');
        var parts = core.Split('.');
        return parts.Length switch
        {
            >= 3 when Version.TryParse($"{parts[0]}.{parts[1]}.{parts[2]}", out var v3) => v3,
            2 when Version.TryParse($"{parts[0]}.{parts[1]}.0", out var v2) => new Version(v2.Major, v2.Minor),
            _ => null,
        };
    }
}
