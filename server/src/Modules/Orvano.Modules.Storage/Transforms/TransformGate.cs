using Microsoft.Extensions.Options;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Transforms;

/// <summary>A transform that could not start in time or found the queue full (spec 0049, AC-8).</summary>
internal sealed class TransformBusyException() : Exception("Too many image transforms are running.");

/// <summary>What a transform made: the file to stream, and whether it is a temporary one to delete after.</summary>
internal sealed record TransformResult(string Path, bool Temporary);

/// <summary>
/// One transform in flight, shared by every request for the same cache path (spec 0049, AC-8). The gate owns it, not a
/// request: it is dropped only while it still waits for a slot and every caller sharing it has gone away; once started
/// it runs to the end so its result reaches the cache. Its temporary result is deleted when the last caller is done.
/// </summary>
internal sealed class TransformWork(string path)
{
    public string Path { get; } = path;

    public TaskCompletionSource<TransformResult> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CancellationTokenSource Abandoned { get; } = new();

    public int Callers { get; set; }

    public bool Started { get; set; }

    public bool Finished { get; set; }
}

/// <summary>
/// The transform gate (spec 0049, AC-8): at most <c>MaxConcurrent</c> transforms at once, callers with no credential
/// held to <c>MaxConcurrent</c> − 1 of them (when there are two or more), at most 4 × <c>MaxConcurrent</c> waiting, a wait
/// of at most <c>QueueTimeout</c>, identical requests sharing one transform, and the <c>422</c>s found after reading the
/// source remembered for 5 minutes. Projects share it fairly (spec 0101, AC-6): each has its own queue, a free slot goes to
/// the waiting project that holds the fewest and waited longest for its turn, and no project fills more than half of the
/// waiting places. A project alone still uses every slot.
/// </summary>
internal sealed class TransformGate
{
    public const int MaxRemembered = 10_000;

    public static readonly TimeSpan RememberFor = TimeSpan.FromMinutes(5);

    private readonly int _slots;
    private readonly int _guestSlots;
    private readonly int _maxWaiting;
    private readonly int _maxWaitingPerProject;
    private readonly TimeSpan _queueTimeout;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, TransformWork> _inFlight = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ErrorDefinition Error, string Detail, DateTimeOffset Until)> _refused = new(StringComparer.Ordinal);

    // The projects with work waiting, the one whose turn is next first; and the slots each project holds.
    private readonly List<ProjectQueue> _turns = [];
    private readonly Dictionary<ProjectId, int> _held = [];
    private int _waiting;
    private int _running;
    private int _runningGuests;
    private long _produced;

    public TransformGate(IOptions<StorageOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        var settings = options.Value.Transforms;
        _slots = settings.MaxConcurrent;
        _guestSlots = Math.Max(1, settings.MaxConcurrent - 1);
        _maxWaiting = 4 * settings.MaxConcurrent;
        _maxWaitingPerProject = _maxWaiting / 2;
        _queueTimeout = settings.QueueTimeout;
        _time = time;
    }

    /// <summary>How many transforms started (for tests: identical requests share one).</summary>
    internal long Produced => Interlocked.Read(ref _produced);

    /// <summary>A <c>422</c> remembered for this cache path, or <see langword="null"/>.</summary>
    public (ErrorDefinition Error, string Detail)? Remembered(string path)
    {
        lock (_lock)
        {
            if (_refused.TryGetValue(path, out var refused))
            {
                if (refused.Until > _time.GetUtcNow())
                {
                    return (refused.Error, refused.Detail);
                }

                _refused.Remove(path);
            }

            return null;
        }
    }

    /// <summary>Remembers a <c>422</c> found after the source was read.</summary>
    public void Remember(string path, ErrorDefinition error, string detail)
    {
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            if (_refused.Count >= MaxRemembered)
            {
                foreach (var (key, value) in _refused.ToList())
                {
                    if (value.Until <= now)
                    {
                        _refused.Remove(key);
                    }
                }

                if (_refused.Count >= MaxRemembered)
                {
                    _refused.Clear();
                }
            }

            _refused[path] = (error, detail, now + RememberFor);
        }
    }

    /// <summary>
    /// Joins the transform in flight for <paramref name="path"/>, or starts one that runs <paramref name="produce"/> once
    /// it holds a slot of <paramref name="project"/>'s turn. The caller awaits <see cref="TransformWork.Done"/>, opens the result, then calls <see cref="Leave"/>.
    /// </summary>
    public TransformWork Join(string path, ProjectId project, bool credentialed, Func<Task<TransformResult>> produce)
    {
        ArgumentNullException.ThrowIfNull(produce);
        TransformWork work;
        lock (_lock)
        {
            if (_inFlight.TryGetValue(path, out var running))
            {
                lock (running)
                {
                    // One every caller already left is being dropped; start afresh rather than share its cancellation.
                    if (running.Callers > 0 || running.Started)
                    {
                        running.Callers++;
                        return running;
                    }
                }
            }

            work = new TransformWork(path) { Callers = 1 };
            _inFlight[path] = work;
        }

        _ = RunAsync(work, project, credentialed, produce);
        return work;
    }

    /// <summary>Leaves a transform: the last caller out drops one still waiting, or deletes a finished temporary result.</summary>
    public static void Leave(TransformWork work)
    {
        ArgumentNullException.ThrowIfNull(work);
        var deleteTemp = false;
        var abandon = false;
        lock (work)
        {
            work.Callers--;
            if (work.Callers > 0)
            {
                return;
            }

            if (!work.Started && !work.Finished)
            {
                abandon = true;
            }
            else if (work.Finished && work.Done.Task.IsCompletedSuccessfully && work.Done.Task.Result.Temporary)
            {
                deleteTemp = true;
            }
        }

        if (abandon)
        {
            try
            {
                work.Abandoned.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // It ended meanwhile.
            }
        }

        if (deleteTemp)
        {
            TransformCache.TryDelete(work.Done.Task.Result.Path);
        }
    }

    private async Task RunAsync(TransformWork work, ProjectId project, bool credentialed, Func<Task<TransformResult>> produce)
    {
        var waiter = new Waiter(project, guest: !credentialed);
        var holds = false;
        try
        {
            await WaitForSlotAsync(waiter, work).ConfigureAwait(false);
            holds = true;

            lock (work)
            {
                if (work.Callers == 0)
                {
                    throw new OperationCanceledException();
                }

                work.Started = true;
            }

            Interlocked.Increment(ref _produced);

            var result = await produce().ConfigureAwait(false);
            Finish(work, result, null);
        }
        catch (Exception exception)
        {
            Finish(work, null, exception);
        }
        finally
        {
            if (holds)
            {
                Release(waiter);
            }

            work.Abandoned.Dispose();
        }
    }

    private async Task WaitForSlotAsync(Waiter waiter, TransformWork work)
    {
        lock (_lock)
        {
            var queue = _turns.Find(q => q.Project == waiter.Project);
            if (queue is null)
            {
                queue = new ProjectQueue(waiter.Project);
                _turns.Add(queue);
            }

            queue.Waiting.AddLast(waiter);
            _waiting++;
            GiveSlots();
            if (!waiter.Granted.Task.IsCompleted && (_waiting > _maxWaiting || queue.Waiting.Count > _maxWaitingPerProject))
            {
                Withdraw(waiter);
                throw new TransformBusyException();
            }
        }

        using var deadline = new CancellationTokenSource(_queueTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, work.Abandoned.Token);
        try
        {
            await waiter.Granted.Task.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_lock)
            {
                // A slot given in the same moment is kept and used, or it would be lost.
                if (!Withdraw(waiter))
                {
                    return;
                }
            }

            if (deadline.IsCancellationRequested && !work.Abandoned.IsCancellationRequested)
            {
                throw new TransformBusyException();
            }

            throw;
        }
    }

    // Under _lock. False when the waiter already left its queue with a slot.
    private bool Withdraw(Waiter waiter)
    {
        var queue = _turns.Find(q => q.Project == waiter.Project);
        if (queue is null || !queue.Waiting.Remove(waiter))
        {
            return false;
        }

        _waiting--;
        if (queue.Waiting.Count == 0)
        {
            _turns.Remove(queue);
        }

        return true;
    }

    private void Release(Waiter waiter)
    {
        lock (_lock)
        {
            _running--;
            _runningGuests -= waiter.Guest ? 1 : 0;
            if (--_held[waiter.Project] == 0)
            {
                _held.Remove(waiter.Project);
            }

            GiveSlots();
        }
    }

    // Under _lock: hands every free slot to the next work that may start.
    private void GiveSlots()
    {
        while (_running < _slots && Next() is { } next)
        {
            var (queue, waiter) = next;
            queue.Waiting.Remove(waiter);
            _waiting--;
            _turns.Remove(queue);
            if (queue.Waiting.Count > 0)
            {
                _turns.Add(queue);
            }

            _running++;
            _runningGuests += waiter.Guest ? 1 : 0;
            _held[waiter.Project] = _held.GetValueOrDefault(waiter.Project) + 1;
            waiter.Granted.SetResult();
        }
    }

    private (ProjectQueue Queue, Waiter Waiter)? Next()
    {
        (ProjectQueue Queue, Waiter Waiter)? best = null;
        var fewest = int.MaxValue;
        foreach (var queue in _turns)
        {
            var held = _held.GetValueOrDefault(queue.Project);
            if (held < fewest && queue.Waiting.FirstOrDefault(w => !w.Guest || _runningGuests < _guestSlots) is { } waiter)
            {
                (best, fewest) = ((queue, waiter), held);
            }
        }

        return best;
    }

    private sealed class Waiter(ProjectId project, bool guest)
    {
        public ProjectId Project { get; } = project;

        public bool Guest { get; } = guest;

        public TaskCompletionSource Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ProjectQueue(ProjectId project)
    {
        public ProjectId Project { get; } = project;

        public LinkedList<Waiter> Waiting { get; } = [];
    }

    private void Finish(TransformWork work, TransformResult? result, Exception? exception)
    {
        lock (_lock)
        {
            if (_inFlight.TryGetValue(work.Path, out var current) && ReferenceEquals(current, work))
            {
                _inFlight.Remove(work.Path);
            }
        }

        bool orphaned;
        lock (work)
        {
            work.Finished = true;
            orphaned = work.Callers == 0;
            if (result is not null)
            {
                work.Done.TrySetResult(result);
            }
            else if (exception is OperationCanceledException)
            {
                work.Done.TrySetCanceled();
            }
            else
            {
                work.Done.TrySetException(exception!);
            }
        }

        // Every caller left while it ran: nobody will open the temporary result.
        if (orphaned && result is { Temporary: true })
        {
            TransformCache.TryDelete(result.Path);
        }
    }
}
