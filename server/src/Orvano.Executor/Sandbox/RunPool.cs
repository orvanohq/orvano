using Microsoft.Extensions.Options;

namespace Orvano.Executor.Sandbox;

/// <summary>One run container the pool knows.</summary>
internal sealed class RunContainer
{
    public required string Name { get; init; }
    public required string ProjectId { get; init; }
    public required string WarmKey { get; init; }
    public required int MemoryMb { get; init; }

    /// <summary>Set once its address is leased.</summary>
    public AddressLease? Lease { get; set; }

    /// <summary>The follow of this container's log (spec 0062, AC-12), made with the container.</summary>
    public RunLogFollower? Logs { get; set; }

    public RunState State { get; set; }
    public DateTimeOffset LastUsed { get; set; }

    /// <summary>The <c>sha256:</c> image it runs.</summary>
    public required string ImageId { get; init; }
}

internal enum RunState
{
    Starting,
    Idle,
    Busy,
}

/// <summary>What <see cref="RunPool.Acquire"/> decided.</summary>
/// <param name="Container">The container to use: an idle one now busy, or a new one in <c>Starting</c>.</param>
/// <param name="Warm">Whether it is a reused idle container.</param>
/// <param name="Evicted">Idle containers taken out of the pool to make room; the caller removes them.</param>
internal sealed record RunTicket(RunContainer Container, bool Warm, IReadOnlyList<RunContainer> Evicted);

/// <summary>
/// The warm pool and its admission rules (spec 0053, AC-6), in memory only. One invocation per container at a time;
/// an idle container is reused only for the same warm key. A new container is admitted under the warm key's
/// concurrency, the project's cap, the executor's cap and the total memory budget; when a cap is reached an idle
/// container is evicted, the project's own least recently used first, then anyone's.
/// </summary>
internal sealed class RunPool(IOptions<ExecutorSettings> options, Naming naming, TimeProvider time)
{
    private readonly Lock _gate = new();
    private readonly List<RunContainer> _containers = [];

    public (int Warm, int Busy) Counts()
    {
        lock (_gate)
        {
            var warm = _containers.Count(c => c.State == RunState.Idle);
            return (warm, _containers.Count - warm);
        }
    }

    /// <exception cref="SandboxBusyException">No container is free and none can be added.</exception>
    public RunTicket Acquire(string projectId, string imageId, string warmKey, int memoryMb, int concurrency)
    {
        var s = options.Value.Sandbox;
        lock (_gate)
        {
            var idle = _containers
                .Where(c => c.State == RunState.Idle && c.WarmKey == warmKey && c.ProjectId == projectId)
                .OrderByDescending(c => c.LastUsed)
                .FirstOrDefault();
            if (idle is not null)
            {
                idle.State = RunState.Busy;
                idle.LastUsed = time.GetUtcNow();
                return new RunTicket(idle, true, []);
            }

            if (_containers.Count(c => c.WarmKey == warmKey) >= concurrency)
            {
                throw new SandboxBusyException("the warm key is at its concurrency");
            }

            var evicted = new List<RunContainer>();
            var remaining = _containers.ToList();

            RunContainer? Victim(bool ownProjectOnly) => remaining
                .Where(c => c.State == RunState.Idle && (!ownProjectOnly || c.ProjectId == projectId))
                .OrderBy(c => c.LastUsed)
                .FirstOrDefault();

            bool Evict(bool ownProjectOnly)
            {
                var victim = Victim(ownProjectOnly) ?? (ownProjectOnly ? null : Victim(false));
                if (victim is null)
                {
                    return false;
                }

                remaining.Remove(victim);
                evicted.Add(victim);
                return true;
            }

            while (remaining.Count(c => c.ProjectId == projectId) >= s.MaxContainersPerProject)
            {
                if (!Evict(ownProjectOnly: true))
                {
                    throw new SandboxBusyException("the project is at its container cap");
                }
            }

            while (remaining.Count >= s.MaxContainers || remaining.Sum(c => c.MemoryMb) + memoryMb > s.MaxTotalMemoryMb)
            {
                if (!Evict(ownProjectOnly: remaining.Any(c => c.State == RunState.Idle && c.ProjectId == projectId)))
                {
                    throw new SandboxBusyException("the executor is at its container or memory cap");
                }
            }

            foreach (var victim in evicted)
            {
                _containers.Remove(victim);
            }

            var created = new RunContainer
            {
                Name = naming.NewRun(),
                ProjectId = projectId,
                WarmKey = warmKey,
                ImageId = imageId,
                MemoryMb = memoryMb,
                State = RunState.Starting,
                LastUsed = time.GetUtcNow(),
            };
            _containers.Add(created);
            return new RunTicket(created, false, evicted);
        }
    }

    /// <summary>Puts a container that answered back in the pool, idle; false when it was doomed meanwhile and must go.</summary>
    public bool ReturnIdle(RunContainer container)
    {
        lock (_gate)
        {
            if (!_containers.Contains(container))
            {
                // A purge or an image delete took it meanwhile.
                return false;
            }

            container.State = RunState.Idle;
            container.LastUsed = time.GetUtcNow();
            return true;
        }
    }

    /// <summary>Takes a container out of the pool; the caller removes it from Docker.</summary>
    public void Forget(RunContainer container)
    {
        lock (_gate)
        {
            _containers.Remove(container);
        }
    }

    /// <summary>Takes out every idle container idle longer than <paramref name="idleFor"/>.</summary>
    public List<RunContainer> TakeExpired(TimeSpan idleFor)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            var expired = _containers.Where(c => c.State == RunState.Idle && now - c.LastUsed >= idleFor).ToList();
            _containers.RemoveAll(expired.Contains);
            return expired;
        }
    }

    /// <summary>Whether the pool still holds <paramref name="container"/>: false once a purge or a reap took it out.</summary>
    public bool Holds(RunContainer container)
    {
        lock (_gate)
        {
            return _containers.Contains(container);
        }
    }

    /// <summary>Takes out every container matching <paramref name="match"/>, busy ones included (a purge or an image
    /// delete): the caller removes them, and a call still running on one ends as <c>crashed</c>.</summary>
    public List<RunContainer> TakeAll(Func<RunContainer, bool> match)
    {
        lock (_gate)
        {
            var taken = _containers.Where(match).ToList();
            _containers.RemoveAll(taken.Contains);
            return taken;
        }
    }
}
