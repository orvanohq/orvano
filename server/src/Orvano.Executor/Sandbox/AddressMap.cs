using System.Collections.Concurrent;
using System.Net;

namespace Orvano.Executor.Sandbox;

/// <summary>What a sandbox container is.</summary>
internal enum SandboxKind
{
    Run,
    Build,
}

/// <summary>A container address the executor assigned, registered before the container starts.</summary>
internal sealed record AddressLease(string ProjectId, IPAddress Address, SandboxKind Kind, string ContainerName);

/// <summary>
/// Every address on every project network, as the executor assigned them (spec 0053, AC-3 and AC-7). The egress proxy
/// asks it who a connection comes from: the local address names the project network, the remote address must be a
/// container registered on that same network.
/// </summary>
internal sealed class AddressMap
{
    private readonly ConcurrentDictionary<IPAddress, AddressLease> _containers = new();
    private readonly ConcurrentDictionary<IPAddress, string> _executorAddresses = new();

    public void AddNetwork(IPAddress executorAddress, string projectId) => _executorAddresses[executorAddress] = projectId;

    public void RemoveNetwork(IPAddress executorAddress) => _executorAddresses.TryRemove(executorAddress, out _);

    public void Register(AddressLease lease) => _containers[lease.Address] = lease;

    /// <summary>Removes this exact lease; false when it was already gone (so a second release frees nothing).</summary>
    public bool Unregister(AddressLease lease) => _containers.TryRemove(new KeyValuePair<IPAddress, AddressLease>(lease.Address, lease));

    /// <summary>The project whose network the executor holds <paramref name="local"/> on, or null.</summary>
    public string? ProjectOf(IPAddress local) =>
        _executorAddresses.TryGetValue(SubnetPool.Normalize(local), out var project) ? project : null;

    /// <summary>The container at <paramref name="remote"/> when it is registered on the network the executor holds
    /// <paramref name="local"/> on; null otherwise.</summary>
    public AddressLease? Source(IPAddress local, IPAddress remote)
    {
        var project = ProjectOf(local);
        if (project is null || !_containers.TryGetValue(SubnetPool.Normalize(remote), out var lease) || lease.ProjectId != project)
        {
            return null;
        }

        return lease;
    }
}
