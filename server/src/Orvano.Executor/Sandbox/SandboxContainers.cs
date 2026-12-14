using Orvano.Executor.Docker;

namespace Orvano.Executor.Sandbox;

/// <summary>Removes sandbox containers and gives their addresses back; the one removal path for runs and builds.</summary>
internal sealed class SandboxContainers(DockerClient docker, ProjectNetworks networks, SiteLogBuffer siteLogs, ILogger<SandboxContainers> logger)
{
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

    /// <summary>Kills and removes the container, then releases its address. Never throws: a failure is logged and the
    /// startup cleanup or the reaper removes what is left.</summary>
    public async Task RemoveAsync(string name, AddressLease? lease)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await docker.RemoveContainerAsync(name, cts.Token);
        }
        catch (Exception e) when (e is DockerException or DockerUnavailableException or OperationCanceledException)
        {
            logger.RemoveFailed(name, e.Message);
        }

        if (lease is not null)
        {
            await networks.ReleaseAsync(lease);
        }
    }
}
