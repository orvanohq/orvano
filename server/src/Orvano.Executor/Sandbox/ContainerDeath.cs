using Orvano.Executor.Docker;

namespace Orvano.Executor.Sandbox;

/// <summary>
/// Whether a container that died was killed for its memory (spec 0053, AC-5 <c>out_of_memory</c> and AC-6
/// <c>out_of_memory</c>). Docker's <c>OOMKilled</c> flag cannot be relied on alone: moby sets it only from containerd's
/// OOM event, and containerd can miss the cgroup's <c>oom_kill</c> entirely when the container exits at once, as a
/// sandbox does when the kernel kills its process (PID 1 is <c>docker-init</c>, which exits with the child). On the
/// GitHub runner (Docker 29.4, kernel 7.0, cgroup v2) the kernel's memory cgroup killed the function, the container
/// stopped with exit 137 and <c>OOMKilled</c> stayed false for good, with no <c>oom</c> event at all, in about one call
/// in forty. So a stop on SIGKILL (exit 137, how the out of memory killer ends a process) counts as out of memory too.
/// Inside a sandbox only the kernel and the executor send SIGKILL (a function can only kill itself), so the caller asks
/// only about a container the executor did not kill (<see cref="RunInvoker"/>, <see cref="BuildRunner"/>).
/// </summary>
internal sealed class ContainerDeath(DockerClient docker, TimeProvider time)
{
    /// <summary>The exit code of a process ended by SIGKILL (128 + 9).</summary>
    public const long KilledExitCode = 137;

    /// <summary>How long to wait for Docker to show a container whose connection broke as stopped.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(5);

    /// <summary>How often to read the container again while waiting.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

    /// <summary>Whether a stopped container's state says it was killed for its memory.</summary>
    public static bool KilledForMemory(bool oomKilled, long exitCode) => oomKilled || exitCode == KilledExitCode;

    /// <summary>
    /// Answers whether the named container, which the executor did not kill, was killed for its memory. A container
    /// that is gone, or still running after <see cref="Settle"/>, answers false; a Docker error is thrown to the caller.
    /// </summary>
    public Task<bool> OutOfMemoryAsync(string name, CancellationToken ct) =>
        OutOfMemoryAsync(async c => (await docker.InspectContainerAsync(name, size: false, c))?.State, time, Settle, Poll, ct);

    /// <summary>
    /// The decision itself, over any way of reading the container's state (unit tested on its own). Docker can show a
    /// container as running for up to two seconds after its process died (moby waits for its streams before it marks the
    /// container stopped), so a running container is read again until it stops or <paramref name="settle"/> passes.
    /// </summary>
    public static async Task<bool> OutOfMemoryAsync(
        Func<CancellationToken, Task<ContainerState?>> inspect, TimeProvider time, TimeSpan settle, TimeSpan poll, CancellationToken ct) =>
        await SettledAsync(inspect, time, settle, poll, ct) is { } state && Dead(state) && KilledForMemory(state.OOMKilled, state.ExitCode);

    /// <summary>Whether Docker shows the container dead: stopped, or flagged as killed for its memory while it still stops.</summary>
    public static bool Dead(ContainerState state) => state.OOMKilled || !state.Running;

    /// <summary>
    /// Reads the state of a container whose connection broke until Docker shows it <see cref="Dead"/> or
    /// <paramref name="settle"/> passes: null when the container is gone, a running state when it still runs after the wait.
    /// </summary>
    public static async Task<ContainerState?> SettledAsync(
        Func<CancellationToken, Task<ContainerState?>> inspect, TimeProvider time, TimeSpan settle, TimeSpan poll, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        while (true)
        {
            var state = await inspect(ct);
            if (state is null || Dead(state) || time.GetElapsedTime(started) >= settle)
            {
                return state;
            }

            await Task.Delay(poll, time, ct);
        }
    }
}
