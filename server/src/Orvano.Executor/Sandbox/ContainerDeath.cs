using Orvano.Executor.Docker;

namespace Orvano.Executor.Sandbox;

/// <summary>
/// Whether a container that died was killed for its memory (spec 0053, AC-5 <c>out_of_memory</c> and AC-6
/// <c>out_of_memory</c>, "the container died with <c>OOMKilled</c>"). Docker records the exit and the kernel's out of
/// memory kill as two separate events, and the kill can arrive after the exit: moby sets <c>OOMKilled</c> only from its
/// own OOM event, which containerd may send after the exit event. So a container that is still running, or that stopped
/// on SIGKILL (exit 137, how the kernel's out of memory killer ends a process) without the flag yet, is read again until
/// the flag appears, it stops another way, or <see cref="Settle"/> passes. Any other exit code answers at once.
/// </summary>
internal sealed class ContainerDeath(DockerClient docker, TimeProvider time)
{
    /// <summary>The exit code of a process ended by SIGKILL (128 + 9).</summary>
    public const long KilledExitCode = 137;

    /// <summary>How long to wait for Docker to record the out of memory kill.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(5);

    /// <summary>How often to read the container again while waiting.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Answers whether the named container was killed for its memory. A container that is gone answers false; a Docker
    /// error is thrown to the caller.
    /// </summary>
    public Task<bool> OutOfMemoryAsync(string name, CancellationToken ct) =>
        OutOfMemoryAsync(async c => (await docker.InspectContainerAsync(name, size: false, c))?.State, time, Settle, Poll, ct);

    /// <summary>The decision itself, over any way of reading the container's state (unit tested on its own).</summary>
    public static async Task<bool> OutOfMemoryAsync(
        Func<CancellationToken, Task<ContainerState?>> inspect, TimeProvider time, TimeSpan settle, TimeSpan poll, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        while (true)
        {
            var state = await inspect(ct);
            if (state is null)
            {
                return false;
            }

            if (state.OOMKilled)
            {
                return true;
            }

            if (!state.Running && state.ExitCode != KilledExitCode)
            {
                return false;
            }

            if (time.GetElapsedTime(started) >= settle)
            {
                return false;
            }

            await Task.Delay(poll, time, ct);
        }
    }
}
