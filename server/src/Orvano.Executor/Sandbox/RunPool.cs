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

    /// <summary>Whether it is a site instance that serves several requests at once (spec 0082, AC-10).</summary>
    public bool Site { get; init; }

    /// <summary>A site instance's project and request key; instances of one address share it across warm keys.</summary>
    public string? SiteKey { get; init; }

    /// <summary>A site instance's request key (deployment and environment), for its log lines.</summary>
    public string? Key { get; init; }

    /// <summary>How many requests a site instance serves at once; 1 for a function container.</summary>
    public int Capacity { get; init; } = 1;

    /// <summary>A site instance's requests in flight, those waiting for it to start included.</summary>
    public int InFlight { get; set; }

    /// <summary>A draining site instance takes no new request and goes when its last one ends.</summary>
    public bool Draining { get; set; }

    /// <summary>When it was admitted.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>A site instance's start: true once ready, false when it never became ready.</summary>
    public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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

/// <summary>What <see cref="RunPool.AcquireSite"/> decided (spec 0082, AC-10).</summary>
/// <param name="Container">The instance the request goes to; its in flight count already holds the request.</param>
/// <param name="Starter">Whether this request admitted the instance and must start it.</param>
/// <param name="ColdStart">Whether the instance was not ready when the request joined it.</param>
/// <param name="Evicted">Idle containers taken out to make room; the caller removes them.</param>
/// <param name="Drained">Idle site instances of the address with another warm key, or past their lifetime; the caller removes them.</param>
internal sealed record SiteTicket(RunContainer Container, bool Starter, bool ColdStart, IReadOnlyList<RunContainer> Evicted, IReadOnlyList<RunContainer> Drained);

/// <summary>
/// The warm pool and its admission rules (spec 0053, AC-6), in memory only. One invocation per container at a time;
/// an idle container is reused only for the same warm key. A new container is admitted under the warm key's
/// concurrency, the project's cap, the executor's cap and the total memory budget; when a cap is reached an idle
/// container is evicted, the project's own least recently used first, then anyone's. Site instances (spec 0082,
/// AC-10) share those caps but take several requests each through <see cref="AcquireSite"/>; a function call never
/// joins a site instance, and a site request never takes a function container.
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
        lock (_gate)
        {
            var idle = _containers
                .Where(c => !c.Site && c.State == RunState.Idle && c.WarmKey == warmKey && c.ProjectId == projectId)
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

            var created = Admit(projectId, memoryMb, () => new RunContainer
            {
                Name = naming.NewRun(),
                ProjectId = projectId,
                WarmKey = warmKey,
                ImageId = imageId,
                MemoryMb = memoryMb,
                State = RunState.Starting,
                LastUsed = time.GetUtcNow(),
                CreatedAt = time.GetUtcNow(),
            }, out var evicted);
            return new RunTicket(created, false, evicted);
        }
    }

    /// <summary>
    /// Admits a site request (spec 0082, AC-10): the ready or starting instance of <paramref name="warmKey"/> with the
    /// fewest requests in flight below its capacity, else a new instance under <paramref name="instances"/> and every
    /// cap of <see cref="Acquire"/>. Instances of the same address with another warm key, and those past
    /// <c>Sandbox:SiteMaxLifetime</c>, drain first. A refused request hands out nothing: the idle ones it drained stay in
    /// the pool, counted, and <see cref="TakeExpired"/> gives them to the reaper.
    /// </summary>
    /// <exception cref="SandboxBusyException">No instance has room and none can be added; there is no queue.</exception>
    public SiteTicket AcquireSite(string projectId, string imageId, string key, string warmKey, int memoryMb, int instances, int perInstance)
    {
        var siteKey = projectId + "\n" + key;
        var now = time.GetUtcNow();
        var lifetime = options.Value.Sandbox.SiteMaxLifetime;
        lock (_gate)
        {
            var drained = new List<RunContainer>();
            foreach (var c in _containers.Where(c => c.Site && !c.Draining
                         && ((c.SiteKey == siteKey && c.WarmKey != warmKey) || now - c.CreatedAt >= lifetime)).ToList())
            {
                c.Draining = true;
                if (c.InFlight == 0 && c.State != RunState.Starting)
                {
                    drained.Add(c);
                }
            }

            SiteTicket Admitted(RunContainer container, bool starter, bool coldStart, IReadOnlyList<RunContainer> evicted)
            {
                _containers.RemoveAll(drained.Contains);
                return new SiteTicket(container, starter, coldStart, evicted, drained);
            }

            var joined = _containers
                .Where(c => c.Site && !c.Draining && c.WarmKey == warmKey && c.ProjectId == projectId && c.InFlight < c.Capacity)
                .OrderBy(c => c.InFlight)
                .ThenBy(c => c.State == RunState.Starting ? 1 : 0)
                .FirstOrDefault();
            if (joined is not null)
            {
                joined.InFlight++;
                var cold = joined.State == RunState.Starting;
                if (!cold)
                {
                    joined.State = RunState.Busy;
                }

                joined.LastUsed = now;
                return Admitted(joined, false, cold, []);
            }

            if (_containers.Count(c => c.WarmKey == warmKey && !c.Draining) >= instances)
            {
                throw new SandboxBusyException("the site's instances are all full");
            }

            var created = Admit(projectId, memoryMb, () => new RunContainer
            {
                Name = naming.NewRun(),
                ProjectId = projectId,
                WarmKey = warmKey,
                ImageId = imageId,
                MemoryMb = memoryMb,
                State = RunState.Starting,
                LastUsed = now,
                CreatedAt = now,
                Site = true,
                SiteKey = siteKey,
                Key = key,
                Capacity = perInstance,
                InFlight = 1,
            }, out var evicted, leaving: drained);
            return Admitted(created, true, true, evicted);
        }
    }

    /// <summary>
    /// A site instance answered its readiness check: requests that waited for it go on. False when a purge or an image
    /// delete took it out while it started, perhaps before Docker had it: then the caller removes it.
    /// </summary>
    public bool SiteReady(RunContainer container)
    {
        lock (_gate)
        {
            if (!_containers.Contains(container))
            {
                return false;
            }

            container.State = container.InFlight > 0 ? RunState.Busy : RunState.Idle;
            container.LastUsed = time.GetUtcNow();
        }

        container.Started.TrySetResult(true);
        return true;
    }

    /// <summary>
    /// Ends one request on a site instance; true when the instance must go now (it drains) and the caller removes it. One
    /// a purge took is the purge's to remove, or its starter's (<see cref="SiteReady"/>).
    /// </summary>
    public bool ReleaseSite(RunContainer container)
    {
        lock (_gate)
        {
            container.InFlight = Math.Max(0, container.InFlight - 1);
            container.LastUsed = time.GetUtcNow();
            if (!_containers.Contains(container))
            {
                return false;
            }

            if (container.InFlight > 0 || container.State == RunState.Starting)
            {
                return false;
            }

            if (container.Draining)
            {
                _containers.Remove(container);
                return true;
            }

            container.State = RunState.Idle;
            return false;
        }
    }

    /// <summary>
    /// Admits a new container under the project, executor and memory caps, evicting idle ones as needed. Those in
    /// <paramref name="leaving"/> no longer count: the caller takes them out once the new one is in.
    /// </summary>
    private RunContainer Admit(
        string projectId, int memoryMb, Func<RunContainer> make, out List<RunContainer> evicted, IReadOnlyCollection<RunContainer>? leaving = null)
    {
        var s = options.Value.Sandbox;
        evicted = [];
        var victims = evicted;
        var remaining = _containers.Except(leaving ?? []).ToList();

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
            victims.Add(victim);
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

        var created = make();
        _containers.Add(created);
        return created;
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

    /// <summary>
    /// Takes out every idle function container idle longer than <paramref name="idleFor"/>, every idle site instance idle
    /// longer than <paramref name="siteIdleFor"/> (scale to zero, spec 0082, AC-10), and every idle draining instance.
    /// </summary>
    public List<RunContainer> TakeExpired(TimeSpan idleFor, TimeSpan siteIdleFor)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            var expired = _containers.Where(c => c.State == RunState.Idle && c.InFlight == 0
                && (c.Draining || now - c.LastUsed >= (c.Site ? siteIdleFor : idleFor))).ToList();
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
