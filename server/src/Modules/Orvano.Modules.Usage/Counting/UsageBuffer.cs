using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Modules.Usage.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Usage.Counting;

/// <summary>A project and the start of a UTC hour: one row of <c>usage.hours</c>.</summary>
internal readonly record struct UsageKey(ProjectId ProjectId, DateTimeOffset Hour);

/// <summary>The four counts of one key, taken out of the buffer for a flush.</summary>
internal readonly record struct UsageCounts(long Requests, long Errors, long FunctionRuns, long FunctionFailures)
{
    public bool IsEmpty => Requests == 0 && Errors == 0 && FunctionRuns == 0 && FunctionFailures == 0;
}

/// <summary>
/// The in memory side of <see cref="IUsageCounter"/> (spec 0084, AC-3): a table keyed by project and UTC hour whose
/// counters change only through <see cref="Interlocked"/>, so counting never waits, throws or touches the database. The
/// hour is fixed when the count is taken. At most <c>Usage:MaxPendingKeys</c> keys are held; a count for a new key past
/// that is dropped and counted on <c>orvano.usage.dropped</c>.
/// </summary>
internal sealed class UsageBuffer : IUsageCounter
{
    private readonly ConcurrentDictionary<UsageKey, Counter> _counts = new();
    private readonly IOptions<UsageOptions> _options;
    private readonly UsageMetrics _metrics;

    public UsageBuffer(IOptions<UsageOptions> options, UsageMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        _options = options;
        _metrics = metrics;
        metrics.Meter.CreateObservableGauge("orvano.usage.pending_keys", () => _counts.Count, description: "Project and hour keys waiting for the next usage flush.");
    }

    /// <summary>The keys held now.</summary>
    public int KeyCount => _counts.Count;

    public void Request(ProjectId projectId, int status, DateTimeOffset at) =>
        Add(new UsageKey(projectId, UsageSql.HourOf(at)), new UsageCounts(1, status >= 500 ? 1 : 0, 0, 0));

    public void FunctionRun(ProjectId projectId, bool failed, DateTimeOffset at) =>
        Add(new UsageKey(projectId, UsageSql.HourOf(at)), new UsageCounts(0, 0, 1, failed ? 1 : 0));

    /// <summary>
    /// Takes every key's counts out (each counter goes to 0 with <see cref="Interlocked.Exchange(ref long, long)"/>) and
    /// removes the keys whose hour ended over an hour before <paramref name="now"/>, so the table holds only the hours
    /// still being counted. A count that lands on a removed key moves to a new one, so none is lost.
    /// </summary>
    public List<KeyValuePair<UsageKey, UsageCounts>> Take(DateTimeOffset now)
    {
        var taken = new List<KeyValuePair<UsageKey, UsageCounts>>();
        var stale = UsageSql.HourOf(now).AddHours(-1);
        foreach (var (key, counter) in _counts)
        {
            if (key.Hour < stale && _counts.TryRemove(new KeyValuePair<UsageKey, Counter>(key, counter)))
            {
                // Retire it before taking its counts: a count that lands on it after this take sees the flag and
                // moves itself to a new key, so nothing is left on a counter no one reads again.
                counter.Retire();
            }

            var counts = counter.Take();
            if (!counts.IsEmpty)
            {
                taken.Add(new KeyValuePair<UsageKey, UsageCounts>(key, counts));
            }
        }

        return taken;
    }

    /// <summary>Puts counts back after a failed write (AC-4); a key no longer held counts against the cap as a new one.</summary>
    public void PutBack(UsageKey key, UsageCounts counts) => Add(key, counts);

    private void Add(UsageKey key, UsageCounts counts)
    {
        if (!_counts.TryGetValue(key, out var counter))
        {
            if (_counts.Count >= _options.Value.MaxPendingKeys)
            {
                _metrics.Dropped();
                return;
            }

            counter = _counts.GetOrAdd(key, static _ => new Counter());
        }

        counter.Add(counts);
        if (counter.IsRetired)
        {
            // Take removed this key while the count was landing. Whatever the take missed is still on the counter:
            // take it back out (each count leaves exactly once, through Interlocked.Exchange) and add it to a live key.
            var missed = counter.Take();
            if (!missed.IsEmpty)
            {
                Add(key, missed);
            }
        }
    }

    private sealed class Counter
    {
        private long _requests;
        private long _errors;
        private long _functionRuns;
        private long _functionFailures;
        private int _retired;

        public bool IsRetired => Volatile.Read(ref _retired) == 1;

        public void Retire() => Interlocked.Exchange(ref _retired, 1);

        public void Add(UsageCounts counts)
        {
            if (counts.Requests != 0)
            {
                Interlocked.Add(ref _requests, counts.Requests);
            }

            if (counts.Errors != 0)
            {
                Interlocked.Add(ref _errors, counts.Errors);
            }

            if (counts.FunctionRuns != 0)
            {
                Interlocked.Add(ref _functionRuns, counts.FunctionRuns);
            }

            if (counts.FunctionFailures != 0)
            {
                Interlocked.Add(ref _functionFailures, counts.FunctionFailures);
            }
        }

        public UsageCounts Take() => new(
            Interlocked.Exchange(ref _requests, 0),
            Interlocked.Exchange(ref _errors, 0),
            Interlocked.Exchange(ref _functionRuns, 0),
            Interlocked.Exchange(ref _functionFailures, 0));
    }
}
