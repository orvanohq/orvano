using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Orvano.Infrastructure.Pipeline;

/// <summary>
/// The instruments on the <c>Orvano.Pipeline</c> meter (spec 0008, "Observability"). No instrument carries a payload.
/// The gauges read values the runner refreshes every 15 seconds.
/// </summary>
public sealed class PipelineMetrics
{
    /// <summary>The meter name that service defaults export.</summary>
    public const string MeterName = "Orvano.Pipeline";

    private readonly Counter<long> _relayed;
    private readonly Counter<long> _delivered;
    private readonly Counter<long> _handlerFailures;
    private readonly Counter<long> _parked;
    private readonly Counter<long> _enqueued;
    private readonly Counter<long> _finished;
    private readonly Histogram<double> _duration;
    private readonly Counter<long> _fired;
    private readonly Histogram<double> _lateness;
    private readonly ConcurrentDictionary<string, long> _lag = new(StringComparer.Ordinal);
    private long _ready;
    private double _oldestReadyAge;
    private long _dead;

    /// <summary>Creates the instruments.</summary>
    public PipelineMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _relayed = meter.CreateCounter<long>("orvano.events.relayed", description: "Events the relay moved from the outbox into the log.");
        _delivered = meter.CreateCounter<long>("orvano.events.delivered", description: "Events a consumer handled, by consumer.");
        _handlerFailures = meter.CreateCounter<long>("orvano.events.handler_failures", description: "Failed consumer handler calls, by consumer.");
        _parked = meter.CreateCounter<long>("orvano.events.parked", description: "Events parked after their last try, by consumer.");
        meter.CreateObservableGauge("orvano.events.consumer_lag", ObserveLag, description: "The log head minus the consumer's bookmark.");
        _enqueued = meter.CreateCounter<long>("orvano.jobs.enqueued", description: "Jobs added, by kind.");
        _finished = meter.CreateCounter<long>("orvano.jobs.finished", description: "Tries that ended, by kind and outcome.");
        _duration = meter.CreateHistogram<double>("orvano.jobs.duration", unit: "s", description: "How long one try ran, by kind.");
        meter.CreateObservableGauge("orvano.jobs.ready", () => Interlocked.Read(ref _ready), description: "Queued jobs that are due.");
        meter.CreateObservableGauge("orvano.jobs.oldest_ready_age", () => Volatile.Read(ref _oldestReadyAge), unit: "s", description: "How long the oldest due job has waited.");
        meter.CreateObservableGauge("orvano.jobs.dead", () => Interlocked.Read(ref _dead), description: "Dead jobs kept.");
        _fired = meter.CreateCounter<long>("orvano.schedules.fired", description: "Due schedule runs, by outcome.");
        _lateness = meter.CreateHistogram<double>("orvano.schedules.lateness", unit: "s", description: "How late a schedule fired.");
    }

    internal void Relayed(int count) => _relayed.Add(count);

    internal void Delivered(string consumer, int count) => _delivered.Add(count, Tag("consumer", consumer));

    internal void HandlerFailed(string consumer) => _handlerFailures.Add(1, Tag("consumer", consumer));

    internal void Parked(string consumer) => _parked.Add(1, Tag("consumer", consumer));

    internal void Lag(string consumer, long lag) => _lag[consumer] = lag;

    internal void JobEnqueued(string kind) => _enqueued.Add(1, Tag("kind", kind));

    internal void JobFinished(string kind, string outcome, TimeSpan duration)
    {
        _finished.Add(1, Tag("kind", kind), Tag("outcome", outcome));
        _duration.Record(duration.TotalSeconds, Tag("kind", kind));
    }

    internal void Gauges(long ready, double oldestReadyAge, long dead)
    {
        Interlocked.Exchange(ref _ready, ready);
        Volatile.Write(ref _oldestReadyAge, oldestReadyAge);
        Interlocked.Exchange(ref _dead, dead);
    }

    internal void ScheduleFired(string outcome) => _fired.Add(1, Tag("outcome", outcome));

    internal void ScheduleLateness(TimeSpan lateness) => _lateness.Record(Math.Max(0, lateness.TotalSeconds));

    private IEnumerable<Measurement<long>> ObserveLag() =>
        _lag.Select(pair => new Measurement<long>(pair.Value, Tag("consumer", pair.Key)));

    private static KeyValuePair<string, object?> Tag(string key, string value) => new(key, value);
}
