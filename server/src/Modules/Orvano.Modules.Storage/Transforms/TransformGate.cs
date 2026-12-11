using Microsoft.Extensions.Options;
using Orvano.Wire.Errors;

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
/// source remembered for 5 minutes.
/// </summary>
internal sealed class TransformGate : IDisposable
{
    public const int MaxRemembered = 10_000;

    public static readonly TimeSpan RememberFor = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _all;
    private readonly SemaphoreSlim? _anonymous;
    private readonly int _maxWaiting;
    private readonly TimeSpan _queueTimeout;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, TransformWork> _inFlight = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ErrorDefinition Error, string Detail, DateTimeOffset Until)> _refused = new(StringComparer.Ordinal);
    private int _waiting;
    private long _produced;

    public TransformGate(IOptions<StorageOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        var settings = options.Value.Transforms;
        _all = new SemaphoreSlim(settings.MaxConcurrent, settings.MaxConcurrent);
        _anonymous = settings.MaxConcurrent >= 2 ? new SemaphoreSlim(settings.MaxConcurrent - 1, settings.MaxConcurrent - 1) : null;
        _maxWaiting = 4 * settings.MaxConcurrent;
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
    /// it holds a slot. The caller awaits <see cref="TransformWork.Done"/>, opens the result, then calls <see cref="Leave"/>.
    /// </summary>
    public TransformWork Join(string path, bool credentialed, Func<Task<TransformResult>> produce)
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

        _ = RunAsync(work, credentialed, produce);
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

    public void Dispose()
    {
        _all.Dispose();
        _anonymous?.Dispose();
    }

    private async Task RunAsync(TransformWork work, bool credentialed, Func<Task<TransformResult>> produce)
    {
        var slots = new List<SemaphoreSlim>(2);
        try
        {
            lock (_lock)
            {
                if (_waiting >= _maxWaiting)
                {
                    throw new TransformBusyException();
                }

                _waiting++;
            }

            try
            {
                using var deadline = new CancellationTokenSource(_queueTimeout, _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, work.Abandoned.Token);
                try
                {
                    if (!credentialed && _anonymous is not null)
                    {
                        await _anonymous.WaitAsync(linked.Token).ConfigureAwait(false);
                        slots.Add(_anonymous);
                    }

                    await _all.WaitAsync(linked.Token).ConfigureAwait(false);
                    slots.Add(_all);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !work.Abandoned.IsCancellationRequested)
                {
                    throw new TransformBusyException();
                }
            }
            finally
            {
                lock (_lock)
                {
                    _waiting--;
                }
            }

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
            foreach (var slot in slots)
            {
                slot.Release();
            }

            work.Abandoned.Dispose();
        }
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
