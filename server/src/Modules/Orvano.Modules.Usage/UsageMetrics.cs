using System.Diagnostics.Metrics;

namespace Orvano.Modules.Usage;

/// <summary>The instruments on the <c>Orvano.Usage</c> meter (spec 0084). Never more than a reason or an outcome.</summary>
internal sealed class UsageMetrics
{
    public const string MeterName = "Orvano.Usage";

    private readonly Counter<long> _dropped;
    private readonly Counter<long> _flushes;
    private readonly Counter<long> _measures;

    public UsageMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        Meter = meterFactory.Create(MeterName);
        _dropped = Meter.CreateCounter<long>("orvano.usage.dropped", description: "Usage counts dropped because the pending key table was full (AC-3).");
        _flushes = Meter.CreateCounter<long>("orvano.usage.flushes", description: "Usage flushes per project, by outcome (ok, gone, failed).");
        _measures = Meter.CreateCounter<long>("orvano.usage.measures", description: "Usage measures per project, by outcome (ok, gone, failed).");
    }

    /// <summary>The meter, for the pending keys gauge.</summary>
    public Meter Meter { get; }

    public void Dropped() => _dropped.Add(1);

    public void Flushed(string outcome) => _flushes.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void Measured(string outcome) => _measures.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
}
