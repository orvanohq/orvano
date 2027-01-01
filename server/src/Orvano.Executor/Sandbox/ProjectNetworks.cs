using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Options;
using Orvano.Executor.Docker;

namespace Orvano.Executor.Sandbox;

/// <summary>One project network the executor has made and joined.</summary>
internal sealed class ProjectNetwork(string projectId, string name, IPNetwork subnet, IPAddress executorAddress)
{
    public string ProjectId { get; } = projectId;
    public string Name { get; } = name;
    public IPNetwork Subnet { get; } = subnet;
    public IPAddress ExecutorAddress { get; } = executorAddress;

    /// <summary>Offsets in use, guarded by the project lock.</summary>
    public HashSet<int> Taken { get; } = [];

    /// <summary>When the last container left, or null while one is on it.</summary>
    public DateTimeOffset? IdleSince { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Whether its removal began: the executor may have left it already, so no container may join it any more.</summary>
    public bool Leaving { get; set; }
}

/// <summary>
/// The per project networks (spec 0053, AC-3): one internal bridge per project with no host address, the executor at
/// <c>.2</c>, every container address assigned here. Subnet picks run under one process wide lock and every change to
/// one project's network under that project's lock, so two calls never take one subnet and the reaper never removes a
/// network between its ensure and its first container.
/// </summary>
internal sealed class ProjectNetworks(
    DockerClient docker,
    SandboxPolicy policy,
    Naming naming,
    AddressMap addresses,
    IOptions<ExecutorSettings> options,
    TimeProvider time,
    ILogger<ProjectNetworks> logger) : IDisposable
{
    /// <summary>The executor's offset on every project network.</summary>
    public const int ExecutorOffset = 2;

    private const int FirstContainerOffset = 3;
    private readonly SemaphoreSlim _subnetLock = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _projectLocks = new();
    private readonly ConcurrentDictionary<string, ProjectNetwork> _networks = new();

    public int Count => _networks.Count;

    public void Dispose() => _subnetLock.Dispose();

    private SandboxSettings Settings => options.Value.Sandbox;

    private string SelfContainer =>
        string.IsNullOrWhiteSpace(Settings.SelfContainer) ? Environment.GetEnvironmentVariable("HOSTNAME") ?? "" : Settings.SelfContainer;

    /// <summary>Ensures the project's network and takes a free address on it, registered before any container uses it.</summary>
    public async Task<(ProjectNetwork Network, AddressLease Lease)> LeaseAsync(string projectId, SandboxKind kind, string containerName, CancellationToken ct)
    {
        var gate = _projectLocks.GetOrAdd(projectId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // A network whose removal began and failed is made again, which removes what is left of it first.
            var network = _networks.TryGetValue(projectId, out var known) && !known.Leaving ? known : await CreateAsync(projectId, ct);
            var last = SubnetPool.Size(network.Subnet.PrefixLength) - 2;
            var offset = Enumerable.Range(FirstContainerOffset, Math.Max(0, last - FirstContainerOffset + 1))
                .FirstOrDefault(o => !network.Taken.Contains(o));
            if (offset == 0)
            {
                throw new SandboxBusyException("the project network has no free address");
            }

            network.Taken.Add(offset);
            network.IdleSince = null;
            var lease = new AddressLease(projectId, SubnetPool.HostAt(network.Subnet, offset), kind, containerName);
            addresses.Register(lease);
            return (network, lease);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Gives an address back after its container is removed; the network's idle clock starts when it is empty.</summary>
    public async Task ReleaseAsync(AddressLease lease)
    {
        if (!addresses.Unregister(lease))
        {
            return;
        }

        var gate = _projectLocks.GetOrAdd(lease.ProjectId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            if (_networks.TryGetValue(lease.ProjectId, out var network))
            {
                network.Taken.Remove(SubnetPool.OffsetOf(network.Subnet, lease.Address));
                if (network.Taken.Count == 0)
                {
                    network.IdleSince = time.GetUtcNow();
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Removes every network idle longer than the idle timeout (the reaper's step).</summary>
    public async Task RemoveIdleAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        foreach (var network in _networks.Values.ToList())
        {
            if (network.IdleSince is { } since && now - since >= Settings.IdleTimeout)
            {
                await RemoveAsync(network.ProjectId, onlyIfIdle: true, ct);
            }
        }
    }

    /// <summary>Leaves and removes one project's network. With <paramref name="onlyIfIdle"/>, only when no container holds an address.</summary>
    public async Task RemoveAsync(string projectId, bool onlyIfIdle, CancellationToken ct)
    {
        var gate = _projectLocks.GetOrAdd(projectId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!_networks.TryGetValue(projectId, out var network) || (onlyIfIdle && network.Taken.Count > 0))
            {
                return;
            }

            network.Leaving = true;
            addresses.RemoveNetwork(network.ExecutorAddress);
            await docker.DisconnectAsync(network.Name, SelfContainer, ct);
            await docker.RemoveNetworkAsync(network.Name, ct);
            _networks.TryRemove(projectId, out _);
            logger.NetworkRemoved(projectId);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ProjectNetwork> CreateAsync(string projectId, CancellationToken ct)
    {
        var name = naming.Network(projectId);
        var pool = SubnetPool.Parse(Settings.SubnetPool);
        await _subnetLock.WaitAsync(ct);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var existing = await docker.ListNetworksAsync(ct);
                if (existing.FirstOrDefault(n => n.Name == name) is { } stale)
                {
                    // Left behind by a crash between create and join: start again from nothing.
                    await docker.DisconnectAsync(name, SelfContainer, ct);
                    await docker.RemoveNetworkAsync(name, ct);
                    existing.Remove(stale);
                }

                var taken = existing
                    .SelectMany(n => n.IPAM?.Config ?? [])
                    .Select(c => IPNetwork.TryParse(c.Subnet, out var subnet) ? (IPNetwork?)subnet : null)
                    .OfType<IPNetwork>();
                var free = pool.FirstFree(Settings.SubnetPrefix, taken)
                    ?? throw new SandboxBusyException("the sandbox subnet pool is full");

                try
                {
                    await docker.CreateNetworkAsync(policy.Network(projectId, free), ct);
                }
                catch (DockerException e) when (attempt < 5 && (e.Status == HttpStatusCode.Conflict
                                                                || e.Message.Contains("overlap", StringComparison.OrdinalIgnoreCase)))
                {
                    logger.SubnetTaken(free);
                    continue;
                }

                var self = SubnetPool.HostAt(free, ExecutorOffset);
                try
                {
                    await docker.ConnectAsync(name, SelfContainer, self.ToString(), ct);
                }
                catch
                {
                    await docker.RemoveNetworkAsync(name, CancellationToken.None);
                    throw;
                }

                var network = new ProjectNetwork(projectId, name, free, self);
                _networks[projectId] = network;
                addresses.AddNetwork(self, projectId);
                logger.NetworkCreated(projectId, network.Subnet);
                return network;
            }
        }
        finally
        {
            _subnetLock.Release();
        }
    }
}

/// <summary>No capacity for this call; answers <c>503</c> <c>sandbox.busy</c>.</summary>
internal sealed class SandboxBusyException(string reason) : Exception(reason);
