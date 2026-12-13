using Orvano.Executor.Docker;
using Orvano.Executor.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>
/// The out of memory decision (spec 0053, AC-5 and AC-6) against each order Docker can report a death in. Docker 29
/// records the exit and the kernel's out of memory kill as two events, and the kill can come second (moby sets
/// <c>OOMKilled</c> only from its own OOM event), which once made a killed run read as <c>crashed</c>.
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
    public async Task An_out_of_memory_kill_recorded_after_the_exit_is_out_of_memory()
    {
        var docker = new Script(Running, KilledUnflagged, KilledUnflagged, KilledUnflagged, KilledFlagged);

        Assert.True(await DecideAsync(docker));
        Assert.Equal(5, docker.Reads);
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
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(143)]
    public async Task Any_exit_but_sigkill_is_not_out_of_memory_and_is_not_waited_on(long exitCode)
    {
        var docker = new Script(new ContainerState("exited", false, false, exitCode, 0), KilledFlagged);

        Assert.False(await DecideAsync(docker));
        Assert.Equal(1, docker.Reads);
    }

    [Fact]
    public async Task A_sigkill_that_Docker_never_flags_is_not_out_of_memory_after_the_settle_time()
    {
        var docker = new Script(KilledUnflagged);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.False(await DecideAsync(docker));
        Assert.True(watch.Elapsed >= Settle, $"gave up after {watch.Elapsed}");
        Assert.True(docker.Reads > 1);
    }

    [Fact]
    public async Task A_container_still_running_after_the_settle_time_is_not_out_of_memory()
    {
        var docker = new Script(Running);

        Assert.False(await DecideAsync(docker));
        Assert.True(docker.Reads > 1);
    }

    [Fact]
    public async Task A_container_that_is_gone_is_not_out_of_memory()
    {
        var docker = new Script([null]);

        Assert.False(await DecideAsync(docker));
        Assert.Equal(1, docker.Reads);
    }

    [Fact]
    public void The_production_wait_covers_Dockers_own_exit_handling()
    {
        // moby's exit handler waits up to 2 seconds for the container's streams before it marks the container stopped.
        Assert.True(ContainerDeath.Settle >= TimeSpan.FromSeconds(3));
        Assert.True(ContainerDeath.Poll <= TimeSpan.FromMilliseconds(100));
    }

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
