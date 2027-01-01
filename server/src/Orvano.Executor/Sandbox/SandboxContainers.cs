using System.Collections.Concurrent;
using Orvano.Executor.Docker;

namespace Orvano.Executor.Sandbox;

/// <summary>Removes sandbox containers and gives their addresses back; the one removal path for runs and builds.</summary>
internal sealed class SandboxContainers(DockerClient docker, ProjectNetworks networks, SiteLogBuffer siteLogs, ILogger<SandboxContainers> logger) : IDisposable
{
    // Containers whose removal failed, with the address each still holds: it may still run, so nothing else gets it.
    private readonly ConcurrentDictionary<string, AddressLease?> _left = new(StringComparer.Ordinal);

    // One second try at a time, so a build never starts under a name that a late removal is about to take away.
    private readonly SemaphoreSlim _retry = new(1, 1);

    public void Dispose() => _retry.Dispose();

    /// <summary>
    /// Removes a run container like <see cref="RemoveAsync(string, AddressLease?)"/>; for a site instance it first writes its
    /// <c>stopped</c> line with <paramref name="reason"/> (spec 0082, AC-12) and stops its log follower.
    /// </summary>
    public async Task RemoveAsync(RunContainer container, string reason)
    {
        if (container.Site)
        {
            container.Logs?.Dispose();
            siteLogs.Stopped(container, reason);
        }

        await RemoveAsync(container.Name, container.Lease);
    }

    /// <summary>Kills and removes the container, then releases its address. Never throws: a failure is logged, the
    /// container keeps its address, and the reaper tries again (<see cref="RetryAsync"/>).</summary>
    public async Task RemoveAsync(string name, AddressLease? lease)
    {
        if (!await TryRemoveAsync(name, lease))
        {
            _left[name] = lease;
        }
    }

    /// <summary>Tries again to remove every container whose removal failed.</summary>
    public async Task RetryAsync(CancellationToken ct)
    {
        foreach (var name in _left.Keys)
        {
            await SettleAsync(name, ct);
        }
    }

    /// <summary>Whether no container of this name waits for its removal, after trying once more when one does.</summary>
    public async Task<bool> SettleAsync(string name, CancellationToken ct)
    {
        await _retry.WaitAsync(ct);
        try
        {
            if (!_left.TryGetValue(name, out var lease))
            {
                return true;
            }

            if (!await TryRemoveAsync(name, lease))
            {
                return false;
            }

            _left.TryRemove(name, out _);
            return true;
        }
        finally
        {
            _retry.Release();
        }
    }

    private async Task<bool> TryRemoveAsync(string name, AddressLease? lease)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await docker.RemoveContainerAsync(name, cts.Token);
        }
        catch (Exception e) when (e is DockerException or DockerUnavailableException or OperationCanceledException)
        {
            logger.RemoveFailed(name, e.Message);
            return false;
        }

        if (lease is not null)
        {
            await networks.ReleaseAsync(lease);
        }

        return true;
    }
}
