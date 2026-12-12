using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Builds;

/// <summary>
/// The in process wake up for log readers that wait (spec 0055, AC-8): one signal per build, its entry removed when its
/// last waiter leaves, and the count of waiting reads per project against <c>Functions:Builds:MaxLogWaitersPerProject</c>.
/// A pulse comes after a batch commits; readers also check the database every second, since a job may run elsewhere.
/// </summary>
internal sealed class BuildLogSignals
{
    private readonly Lock _gate = new();
    private readonly Dictionary<BuildId, Entry> _builds = [];
    private readonly Dictionary<ProjectId, int> _waiters = [];

    /// <summary>Takes a waiting slot of the project, or answers false when all are taken.</summary>
    public bool TryEnter(ProjectId projectId, int max)
    {
        lock (_gate)
        {
            var count = _waiters.GetValueOrDefault(projectId);
            if (count >= max)
            {
                return false;
            }

            _waiters[projectId] = count + 1;
            return true;
        }
    }

    public void Leave(ProjectId projectId)
    {
        lock (_gate)
        {
            if (_waiters.TryGetValue(projectId, out var count))
            {
                if (count <= 1)
                {
                    _waiters.Remove(projectId);
                }
                else
                {
                    _waiters[projectId] = count - 1;
                }
            }
        }
    }

    /// <summary>Starts watching a build: the task completes at its next pulse. Call <see cref="Unwatch"/> once done.</summary>
    public Task Watch(BuildId buildId)
    {
        lock (_gate)
        {
            if (!_builds.TryGetValue(buildId, out var entry))
            {
                entry = new Entry();
                _builds[buildId] = entry;
            }

            entry.Waiters++;
            return entry.Pulse.Task;
        }
    }

    public void Unwatch(BuildId buildId)
    {
        lock (_gate)
        {
            if (_builds.TryGetValue(buildId, out var entry) && --entry.Waiters <= 0)
            {
                _builds.Remove(buildId);
            }
        }
    }

    /// <summary>Wakes every reader of the build. Call after the batch's commit.</summary>
    public void Pulse(BuildId buildId)
    {
        TaskCompletionSource? pulse = null;
        lock (_gate)
        {
            if (_builds.TryGetValue(buildId, out var entry))
            {
                pulse = entry.Pulse;
                entry.Pulse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        pulse?.TrySetResult();
    }

    /// <summary>How many builds have a reader now (tests).</summary>
    internal int Watched
    {
        get
        {
            lock (_gate)
            {
                return _builds.Count;
            }
        }
    }

    private sealed class Entry
    {
        public int Waiters { get; set; }

        public TaskCompletionSource Pulse { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
