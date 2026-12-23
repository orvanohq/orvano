using Microsoft.Extensions.Options;
using Orvano.Executor.Docker;

namespace Orvano.Executor.Sandbox;

/// <summary>
/// Whether Docker itself holds a build's writable layer to <c>Builds:MaxDiskMb</c> (spec 0101, AC-5). Docker takes a size
/// for a container only on some storage drivers, and with the containerd image store it takes the size and does nothing with
/// it, so the driver is asked first and a refused create answers the rest. What was learned holds until the executor restarts.
/// </summary>
internal sealed class BuildDiskQuota(DockerClient docker, IOptions<ExecutorSettings> options, ILogger<BuildDiskQuota> logger)
{
    public const string Auto = "auto";
    public const string Required = "required";
    public const string Off = "off";

    private const string SnapshotterDriver = "io.containerd.snapshotter.";

    private volatile Answer? _answer;

    private string Mode => options.Value.Builds.DiskQuota;

    /// <summary>
    /// Creates the build container through <paramref name="create"/>, which is told whether to ask for the size. Throws
    /// <see cref="DiskQuotaUnavailableException"/> when the size is required and Docker cannot hold it.
    /// </summary>
    public async Task CreateAsync(Func<bool, Task> create, CancellationToken ct)
    {
        if (Mode == Off || (_answer is null && !await IsKeptByDriverAsync(ct)) || _answer is { Held: false })
        {
            await WithoutAsync(create);
            return;
        }

        try
        {
            await create(true);
            _answer = new Answer(true);
        }
        catch (DockerException e) when (IsQuotaRefusal(e.Message))
        {
            Learn(held: false);
            await WithoutAsync(create);
        }
    }

    /// <summary>Whether Docker's error says that its storage driver takes no size.</summary>
    internal static bool IsQuotaRefusal(string message) =>
        message.Contains("storage-opt", StringComparison.OrdinalIgnoreCase)
        || message.Contains("storage opt", StringComparison.OrdinalIgnoreCase)
        || message.Contains("pquota", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="info"/> is a Docker that stores images in containerd, which takes a size and ignores it.</summary>
    internal static bool IgnoresSize(DockerInfo info) =>
        info.DriverStatus?.Any(pair => pair is ["driver-type", var type, ..] && type.StartsWith(SnapshotterDriver, StringComparison.Ordinal)) == true;

    private async Task<bool> IsKeptByDriverAsync(CancellationToken ct)
    {
        if (!IgnoresSize(await docker.InfoAsync(ct)))
        {
            return true;
        }

        Learn(held: false);
        return false;
    }

    private Task WithoutAsync(Func<bool, Task> create) =>
        Mode == Required ? throw new DiskQuotaUnavailableException() : create(false);

    private void Learn(bool held)
    {
        _answer = new Answer(held);
        logger.DiskQuotaUnavailable();
    }

    private sealed record Answer(bool Held);
}

/// <summary><c>Builds:DiskQuota</c> is <c>required</c> and Docker's storage driver cannot hold a size.</summary>
internal sealed class DiskQuotaUnavailableException() : Exception("Docker's storage driver cannot limit a container's disk");

/// <summary>
/// When a running build's writable layer is due to be measured (spec 0101, AC-5): every
/// <c>Builds:DiskCheckInterval</c>, and at once when the host's free space fell by more than the build has left, because
/// this build may be what filled it.
/// </summary>
internal sealed class DiskWatch(long maxBytes, TimeSpan interval, long? freeAtStart, TimeProvider time)
{
    /// <summary>How often the free space is read.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);

    // Measuring walks the layer, so a host that something else keeps filling is not walked at every tick.
    private static readonly TimeSpan MinimumGap = TimeSpan.FromMilliseconds(250);

    private DateTimeOffset _measuredAt = time.GetUtcNow();
    private long _size;
    private long? _free = freeAtStart;

    /// <summary>Whether to measure now, with the host's free space or null when it cannot be read.</summary>
    public bool IsDue(long? free)
    {
        var age = time.GetUtcNow() - _measuredAt;
        return age >= interval || (age >= MinimumGap && free is { } now && _free is { } before && before - now > maxBytes - _size);
    }

    /// <summary>Takes a measurement and the free space at that moment.</summary>
    public void Measured(long size, long? free)
    {
        _measuredAt = time.GetUtcNow();
        _size = size;
        _free = free;
    }

    /// <summary>The free space of the disk the executor's own root lies on, which is Docker's data disk, or null when it cannot be read.</summary>
    public static long? FreeSpace()
    {
        try
        {
            return new DriveInfo("/").AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
