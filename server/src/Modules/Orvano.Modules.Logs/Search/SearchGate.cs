using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Logs.Search;

/// <summary>
/// The search bounds of one process (spec 0065, AC-7): each caller may run <c>Logs:Search:PerMinute</c> searches a fixed
/// minute per project, and the process runs at most <c>Logs:Search:MaxConcurrent</c> at once, refused at once past that.
/// </summary>
internal sealed class SearchGate(IOptions<LogsOptions> options) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(options.Value.Search.MaxConcurrent, options.Value.Search.MaxConcurrent);
    private readonly ConcurrentDictionary<string, Window> _callers = new(StringComparer.Ordinal);

    /// <summary>Counts one search; null when it fits, else the seconds until the caller's minute ends.</summary>
    public int? Count(ProjectId project, Actor actor, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var minute = now.ToUnixTimeSeconds() / 60;
        var key = $"{project}:{actor.Type.ToName()}:{actor.Id:N}";
        var window = _callers.GetOrAdd(key, _ => new Window());
        lock (window)
        {
            if (window.Minute != minute)
            {
                window.Minute = minute;
                window.Count = 0;
            }

            if (window.Count >= options.Value.Search.PerMinute)
            {
                return (int)Math.Max(1, ((minute + 1) * 60) - now.ToUnixTimeSeconds());
            }

            window.Count++;
        }

        if (_callers.Count > 10_000)
        {
            foreach (var (stale, old) in _callers)
            {
                if (old.Minute < minute)
                {
                    _callers.TryRemove(new KeyValuePair<string, Window>(stale, old));
                }
            }
        }

        return null;
    }

    /// <summary>Takes a process slot at once; null when none is free. Dispose the answer to give it back.</summary>
    public IDisposable? TryEnter() => _slots.Wait(0) ? new Lease(_slots) : null;

    public void Dispose() => _slots.Dispose();

    private sealed class Window
    {
        public long Minute { get; set; } = long.MinValue;

        public int Count { get; set; }
    }

    private sealed class Lease(SemaphoreSlim slots) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                slots.Release();
            }
        }
    }
}
