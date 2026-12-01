using System.Collections.Concurrent;
using System.Net;

namespace Orvano.Modules.Auth.Sessions;

/// <summary>
/// Bounds the database reads that rejected session cookies cost (review 2026-12-01). <c>Identify</c> runs before the
/// rate limit (spec 0006), so without this a caller sending random cookies would cost one session lookup per request
/// with nothing counting it. Each client address may have <see cref="MaxRejectedPerWindow"/> rejected lookups per
/// <see cref="Window"/>; past that its cookies are not looked up until the window ends, which counts as "could not
/// check": no caller, and the cookie is not cleared. A valid session is never counted.
/// </summary>
internal sealed class RejectedCookieLimiter(TimeProvider time)
{
    public const int MaxRejectedPerWindow = 60;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private const int PruneAbove = 10_000;

    private readonly ConcurrentDictionary<string, Counter> _counters = new(StringComparer.Ordinal);

    /// <summary>Whether a cookie from this address may be looked up now.</summary>
    public bool Allows(IPAddress? address) =>
        !_counters.TryGetValue(Key(address), out var counter) || counter.WindowStart != CurrentWindow() || counter.Count < MaxRejectedPerWindow;

    /// <summary>Counts one rejected cookie from this address.</summary>
    public void Rejected(IPAddress? address)
    {
        var window = CurrentWindow();
        _counters.AddOrUpdate(Key(address), _ => new Counter(window, 1), (_, old) => old.WindowStart == window ? old with { Count = old.Count + 1 } : new Counter(window, 1));
        if (_counters.Count > PruneAbove)
        {
            foreach (var (key, counter) in _counters)
            {
                if (counter.WindowStart != window)
                {
                    _counters.TryRemove(key, out _);
                }
            }
        }
    }

    private long CurrentWindow() => time.GetUtcNow().UtcTicks / Window.Ticks;

    private static string Key(IPAddress? address) => address?.ToString() ?? "unknown";

    private sealed record Counter(long WindowStart, int Count);
}
