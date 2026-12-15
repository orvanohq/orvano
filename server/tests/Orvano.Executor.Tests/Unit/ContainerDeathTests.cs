using Orvano.Executor.Docker;
using Orvano.Executor.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>
/// The out of memory decision (spec 0053, AC-5 and AC-6) against each way Docker can report a death. On the GitHub
/// runner the kernel's memory cgroup killed the function, yet Docker reported exit 137 with <c>OOMKilled</c> false and
/// never sent its <c>oom</c> event (about one call in forty), which made a killed run read as <c>crashed</c>.
/// </summary>
public sealed class ContainerDeathTests
{
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(1);

    private static readonly ContainerState Running = new("running", true, false, 0, 42);
    private static readonly ContainerState KilledUnflagged = new("exited", false, false, ContainerDeath.KilledExitCode, 0);
    private static readonly ContainerState KilledFlagged = new("exited", false, true, ContainerDeath.KilledExitCode, 0);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_sigkill_that_Docker_never_flags_is_out_of_memory_at_once()
    {
        // What the runner showed: running, then exited 137 with no flag, and the flag never came.
        var docker = new Script(Running, KilledUnflagged);

        Assert.True(await DecideAsync(docker));
        Assert.Equal(2, docker.Reads);
    }

    [Fact]
    public async Task An_out_of_memory_kill_recorded_with_the_exit_answers_at_once()
    {
        var docker = new Script(KilledFlagged);

        Assert.True(await DecideAsync(docker));
        Assert.Equal(1, docker.Reads);
    }

    [Fact]
    public async Task The_flag_counts_even_while_Docker_still_shows_the_container_running()
    {
        var docker = new Script(Running, Running with { OOMKilled = true });

        Assert.True(await DecideAsync(docker));
        Assert.Equal(2, docker.Reads);
    }

    [Fact]
    public async Task The_flag_counts_whatever_the_exit_code()
    {
        var docker = new Script(new ContainerState("exited", false, true, 1, 0));

        Assert.True(await DecideAsync(docker));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(134)]
    [InlineData(143)]
    public async Task Any_exit_but_sigkill_is_not_out_of_memory_and_is_not_waited_on(long exitCode)
    {
        var docker = new Script(new ContainerState("exited", false, false, exitCode, 0), KilledFlagged);

        Assert.False(await DecideAsync(docker));
        Assert.Equal(1, docker.Reads);
    }

    [Fact]
    public async Task A_container_Docker_still_shows_running_is_read_until_it_stops()
    {
        var docker = new Script(Running, Running, Running, KilledUnflagged);

        Assert.True(await DecideAsync(docker));
        Assert.Equal(4, docker.Reads);
    }

    [Fact]
    public async Task A_container_still_running_after_the_settle_time_is_not_out_of_memory()
    {
        var docker = new Script(Running);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.False(await DecideAsync(docker));
        Assert.True(watch.Elapsed >= Settle, $"gave up after {watch.Elapsed}");
        Assert.True(docker.Reads > 1);
    }

    [Fact]
    public async Task A_container_that_is_gone_is_not_out_of_memory()
    {
        var docker = new Script([null]);

        Assert.False(await DecideAsync(docker));
        Assert.Equal(1, docker.Reads);
    }

    [Theory]
    [InlineData(false, 137, true)]
    [InlineData(true, 137, true)]
    [InlineData(true, 0, true)]
    [InlineData(false, 0, false)]
    [InlineData(false, 1, false)]
    [InlineData(false, 143, false)]
    public void A_stopped_build_is_judged_by_the_same_rule(bool oomKilled, long exitCode, bool expected) =>
        Assert.Equal(expected, ContainerDeath.KilledForMemory(oomKilled, exitCode));

    [Fact]
    public void The_production_wait_covers_Dockers_own_exit_handling()
    {
        // moby's exit handler waits up to 2 seconds for the container's streams before it marks the container stopped.
        Assert.True(ContainerDeath.Settle >= TimeSpan.FromSeconds(3));
        Assert.True(ContainerDeath.Poll <= TimeSpan.FromMilliseconds(100));
    }

    [Fact]
    public async Task A_site_instance_Docker_still_shows_running_after_its_connection_broke_is_read_until_it_goes()
    {
        // The NextSiteTests flake (spec 0082, AC-13): one read showed the killed instance running, so it stayed in the
        // pool and the next request joined it, answering out_of_memory or a timeout instead of 200 from a new instance.
        var docker = new Script(Running, Running, KilledUnflagged);

        Assert.Equal("out_of_memory", await SiteDiedAsync(docker));
        Assert.Equal(3, docker.Reads);
    }

    [Fact]
    public async Task A_site_instance_still_running_after_the_settle_time_stays()
    {
        var docker = new Script(Running);

        Assert.Null(await SiteDiedAsync(docker));
        Assert.True(docker.Reads > 1);
    }

    [Fact]
    public async Task A_site_instance_flagged_while_still_running_goes_as_out_of_memory()
    {
        Assert.Equal("out_of_memory", await SiteDiedAsync(new Script(Running with { OOMKilled = true })));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(143)]
    public async Task A_site_instance_that_exited_otherwise_goes_as_crashed(long exitCode)
    {
        Assert.Equal("crashed", await SiteDiedAsync(new Script(new ContainerState("exited", false, false, exitCode, 0))));
    }

    [Fact]
    public async Task A_site_instance_that_is_gone_goes_as_crashed()
    {
        Assert.Equal("crashed", await SiteDiedAsync(new Script([null])));
    }

    private static Task<string?> SiteDiedAsync(Script docker) =>
        SiteInvoker.DiedAsync(docker.InspectAsync, TimeProvider.System, Settle, Poll, Cancel);

    private static Task<bool> DecideAsync(Script docker) =>
        ContainerDeath.OutOfMemoryAsync(docker.InspectAsync, TimeProvider.System, Settle, Poll, Cancel);

    /// <summary>Answers the given states in order, then repeats the last one.</summary>
    private sealed class Script(params ContainerState?[] states)
    {
        public int Reads { get; private set; }

        public Task<ContainerState?> InspectAsync(CancellationToken ct)
        {
            var state = states[Math.Min(Reads, states.Length - 1)];
            Reads++;
            return Task.FromResult(state);
        }
    }
}
