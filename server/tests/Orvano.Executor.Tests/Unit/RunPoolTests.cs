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

        Assert.Equal([idle], pool.TakeExpired(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)));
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

    [Fact]
    public void Site_requests_share_an_instance_up_to_requests_per_instance_then_add_one_up_to_instances()
    {
        var pool = Pool();
        var first = Site(pool, "w", instances: 2, perInstance: 2);
        Assert.True(first.Starter);
        Assert.True(first.ColdStart);

        var joined = Site(pool, "w", instances: 2, perInstance: 2);
        Assert.Same(first.Container, joined.Container);
        Assert.False(joined.Starter);
        Assert.True(joined.ColdStart);

        var second = Site(pool, "w", instances: 2, perInstance: 2);
        Assert.NotSame(first.Container, second.Container);
        Assert.True(second.Starter);

        Site(pool, "w", instances: 2, perInstance: 2);
        Assert.Throws<SandboxBusyException>(() => Site(pool, "w", instances: 2, perInstance: 2));
    }

    [Fact]
    public void A_request_goes_to_the_ready_instance_with_the_fewest_in_flight_and_is_warm_once_it_is_ready()
    {
        var pool = Pool();
        var a = Site(pool, "w", instances: 2, perInstance: 3).Container;
        pool.SiteReady(a);
        Site(pool, "w", instances: 2, perInstance: 3);
        var b = Site(pool, "w", instances: 2, perInstance: 1).Container;
        Assert.Same(a, b);
        Assert.Equal(3, a.InFlight);

        var c = Site(pool, "w", instances: 2, perInstance: 3);
        Assert.NotSame(a, c.Container);
        pool.SiteReady(c.Container);
        pool.ReleaseSite(a);
        pool.ReleaseSite(a);

        var warm = Site(pool, "w", instances: 2, perInstance: 3);
        Assert.Same(a, warm.Container);
        Assert.False(warm.ColdStart);
    }

    [Fact]
    public void A_function_ticket_never_shares_a_container_and_never_joins_a_site_instance()
    {
        var pool = Pool();
        var site = Site(pool, "w", instances: 1, perInstance: 5).Container;
        pool.SiteReady(site);
        pool.ReleaseSite(site);

        var first = pool.Acquire(A, "img", "w", 128, 5).Container;
        var second = pool.Acquire(A, "img", "w", 128, 5).Container;
        Assert.NotSame(first, second);
        Assert.NotSame(site, first);
        Assert.NotSame(site, second);
        Assert.False(first.Site);
    }

    [Fact]
    public void A_new_warm_key_for_the_same_address_drains_the_old_instances()
    {
        var pool = Pool();
        var busy = Site(pool, "old", instances: 2, perInstance: 1).Container;
        pool.SiteReady(busy);
        var other = Site(pool, "old", instances: 2, perInstance: 1).Container;
        Assert.NotSame(busy, other);
        pool.SiteReady(other);
        pool.ReleaseSite(other);

        var fresh = Site(pool, "new", instances: 2, perInstance: 5);
        Assert.Equal([other], fresh.Drained);
        Assert.True(busy.Draining);
        Assert.True(pool.ReleaseSite(busy));
        Assert.False(pool.Holds(busy));
        Assert.True(pool.Holds(fresh.Container));
    }

    [Fact]
    public void An_instance_past_its_lifetime_drains_and_an_idle_instance_scales_to_zero()
    {
        var pool = Pool();
        var old = Site(pool, "w", instances: 2, perInstance: 5).Container;
        pool.SiteReady(old);
        pool.ReleaseSite(old);
        _time.Advance(TimeSpan.FromHours(7));

        var next = Site(pool, "w", instances: 2, perInstance: 5);
        Assert.Equal([old], next.Drained);
        pool.SiteReady(next.Container);
        pool.ReleaseSite(next.Container);

        Assert.Empty(pool.TakeExpired(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)));
        _time.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal([next.Container], pool.TakeExpired(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)));
    }

    [Fact]
    public void A_refused_site_request_takes_no_drained_instance_out_and_the_reaper_gets_it()
    {
        var pool = Pool(totalMemory: 512);
        var old = Site(pool, "old", instances: 1, perInstance: 5).Container;
        pool.SiteReady(old);
        pool.ReleaseSite(old);

        // Too large even with the old instance gone.
        Assert.Throws<SandboxBusyException>(() => pool.AcquireSite(A, "img", "sdp_x:production", "new", 1024, 1, 5));

        Assert.True(old.Draining);
        Assert.True(pool.Holds(old));
        Assert.Equal((1, 0), pool.Counts());
        Assert.Equal([old], pool.TakeExpired(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)));
    }

    [Fact]
    public void A_request_refused_by_full_instances_leaves_another_sites_aged_instance_to_the_reaper()
    {
        var pool = Pool();
        var aged = pool.AcquireSite(B, "img", "sdp_y:production", "other", 128, 1, 1).Container;
        pool.SiteReady(aged);
        pool.ReleaseSite(aged);
        _time.Advance(TimeSpan.FromHours(5));
        Site(pool, "w", instances: 1, perInstance: 1);
        _time.Advance(TimeSpan.FromHours(2));

        Assert.Throws<SandboxBusyException>(() => Site(pool, "w", instances: 1, perInstance: 1));

        Assert.True(pool.Holds(aged));
        Assert.Equal([aged], pool.TakeExpired(TimeSpan.FromHours(10), TimeSpan.FromHours(10)));
    }

    [Fact]
    public void A_drained_instance_makes_room_for_the_request_that_drained_it()
    {
        var pool = Pool(max: 1);
        var old = Site(pool, "old", instances: 1, perInstance: 5).Container;
        pool.SiteReady(old);
        pool.ReleaseSite(old);

        var fresh = Site(pool, "new", instances: 1, perInstance: 5);

        Assert.Equal([old], fresh.Drained);
        Assert.Empty(fresh.Evicted);
        Assert.False(pool.Holds(old));
    }

    [Fact]
    public void A_site_instance_a_purge_took_while_it_started_is_not_ready_and_answers_so()
    {
        var pool = Pool();
        var starting = Site(pool, "w", instances: 1, perInstance: 5).Container;
        Assert.Equal([starting], pool.TakeAll(c => c.ProjectId == A));

        Assert.False(pool.SiteReady(starting));
        Assert.False(starting.Started.Task.IsCompleted);
    }

    [Fact]
    public void Site_instances_count_against_the_project_cap_and_only_idle_ones_are_evicted()
    {
        var pool = Pool(perProject: 2);
        var busy = Site(pool, "w1", instances: 1, perInstance: 1).Container;
        var idle = Site(pool, "w2", instances: 1, perInstance: 1).Container;
        pool.SiteReady(busy);
        pool.SiteReady(idle);
        pool.ReleaseSite(idle);

        var third = pool.Acquire(A, "img", "fn", 128, 5);
        Assert.Equal([idle], third.Evicted);
        Assert.Throws<SandboxBusyException>(() => Site(pool, "w3", instances: 1, perInstance: 1));
    }

    private static SiteTicket Site(RunPool pool, string warmKey, int instances, int perInstance) =>
        pool.AcquireSite(A, "img", "sdp_x:production", warmKey, 128, instances, perInstance);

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
