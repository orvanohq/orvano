using Orvano.Executor.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>Warm reuse, admission and eviction (spec 0053, AC-6), on a hand driven clock.</summary>
public sealed class RunPoolTests
{
    private const string A = "prj_01m9k3hhx7e17rphgf4gyakzxa";
    private const string B = "prj_01m9k3hhx7e17rphgf4gyakzxb";
    private readonly ManualTime _time = new();

    [Fact]
    public void An_idle_container_is_reused_only_for_the_same_warm_key_and_project()
    {
        var pool = Pool();
        var first = pool.Acquire(A, "img", "k1", 128, 5).Container;
        pool.ReturnIdle(first);

        Assert.Same(first, pool.Acquire(A, "img", "k1", 128, 5).Container);
        pool.ReturnIdle(first);
        Assert.NotSame(first, pool.Acquire(A, "img", "k2", 128, 5).Container);
        Assert.NotSame(first, pool.Acquire(B, "img", "k1", 128, 5).Container);
    }

    [Fact]
    public void A_busy_container_is_never_handed_out_twice()
    {
        var pool = Pool();
        var first = pool.Acquire(A, "img", "k", 128, 5);
        var second = pool.Acquire(A, "img", "k", 128, 5);

        Assert.False(second.Warm);
        Assert.NotSame(first.Container, second.Container);
    }

    [Fact]
    public void The_warm_key_concurrency_caps_new_containers()
    {
        var pool = Pool();
        pool.Acquire(A, "img", "k", 128, 2);
        pool.Acquire(A, "img", "k", 128, 2);

        Assert.Throws<SandboxBusyException>(() => pool.Acquire(A, "img", "k", 128, 2));
    }

    [Fact]
    public void At_the_project_cap_the_project_own_idle_container_is_evicted_least_recently_used_first()
    {
        var pool = Pool(perProject: 2);
        var old = Idle(pool, A, "k1");
        _time.Advance(TimeSpan.FromSeconds(1));
        var newer = Idle(pool, A, "k2");

        var ticket = pool.Acquire(A, "img", "k3", 128, 5);

        Assert.Equal([old], ticket.Evicted);
        Assert.NotSame(newer, ticket.Container);
    }

    [Fact]
    public void At_the_project_cap_with_none_idle_the_call_is_busy()
    {
        var pool = Pool(perProject: 1);
        pool.Acquire(A, "img", "k1", 128, 5);

        Assert.Throws<SandboxBusyException>(() => pool.Acquire(A, "img", "k2", 128, 5));
    }

    [Fact]
    public void At_the_executor_cap_the_project_own_idle_goes_first_then_anyone_else()
    {
        var pool = Pool(max: 2);
        var other = Idle(pool, B, "k");
        _time.Advance(TimeSpan.FromSeconds(1));
        var own = Idle(pool, A, "k1");

        Assert.Equal([own], pool.Acquire(A, "img", "k2", 128, 5).Evicted);
        Assert.Equal([other], pool.Acquire(A, "img", "k3", 128, 5).Evicted);
    }

    [Fact]
    public void The_memory_budget_evicts_until_the_new_container_fits()
    {
        var pool = Pool(totalMemory: 1024);
        var first = Idle(pool, B, "k1", 512);
        _time.Advance(TimeSpan.FromSeconds(1));
        var second = Idle(pool, B, "k2", 512);

        var ticket = pool.Acquire(A, "img", "k", 1024, 5);

        Assert.Equal([first, second], ticket.Evicted);
    }

    [Fact]
    public void With_every_container_busy_at_a_global_cap_the_call_is_busy()
    {
        var pool = Pool(max: 1);
        pool.Acquire(B, "img", "k", 128, 5);

        Assert.Throws<SandboxBusyException>(() => pool.Acquire(A, "img", "k", 128, 5));
    }

    [Fact]
    public void Only_idle_containers_past_the_idle_timeout_expire()
    {
        var pool = Pool();
        var idle = Idle(pool, A, "k1");
        pool.Acquire(A, "img", "k2", 128, 5);
        _time.Advance(TimeSpan.FromMinutes(6));

        Assert.Equal([idle], pool.TakeExpired(TimeSpan.FromMinutes(5)));
        Assert.Equal((0, 1), pool.Counts());
    }

    [Fact]
    public void A_container_taken_by_a_purge_is_not_returned_to_the_pool()
    {
        var pool = Pool();
        var busy = pool.Acquire(A, "img", "k", 128, 5).Container;

        Assert.Equal([busy], pool.TakeAll(c => c.ProjectId == A));
        Assert.False(pool.ReturnIdle(busy));
        Assert.Equal((0, 0), pool.Counts());
    }

    [Fact]
    public void A_busy_container_is_held_until_a_purge_takes_it_so_its_sigkill_is_not_read_as_out_of_memory()
    {
        var pool = Pool();
        var busy = pool.Acquire(A, "img", "k", 128, 5).Container;
        Assert.True(pool.Holds(busy));

        pool.TakeAll(c => c.ProjectId == A);

        Assert.False(pool.Holds(busy));
    }

    private static RunContainer Idle(RunPool pool, string project, string key, int memory = 128)
    {
        var container = pool.Acquire(project, "img", key, memory, 5).Container;
        pool.ReturnIdle(container);
        return container;
    }

    private RunPool Pool(int max = 50, int perProject = 10, int totalMemory = 4096)
    {
        var options = Settings.Options(s =>
        {
            s.Sandbox.MaxContainers = max;
            s.Sandbox.MaxContainersPerProject = perProject;
            s.Sandbox.MaxTotalMemoryMb = totalMemory;
        });
        return new RunPool(options, new Naming(options), _time);
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
