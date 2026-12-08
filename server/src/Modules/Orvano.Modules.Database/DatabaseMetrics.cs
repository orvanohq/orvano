using System.Diagnostics.Metrics;

namespace Orvano.Modules.Database;

/// <summary>The instruments on the <c>Orvano.Database</c> meter (spec 0028, "Observability"). Dry runs are never counted.</summary>
internal sealed class DatabaseMetrics
{
    public const string MeterName = "Orvano.Database";

    private readonly Counter<long> _migrations;
    private readonly Histogram<double> _duration;

    public DatabaseMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _migrations = meter.CreateCounter<long>("orvano.db.migrations", description: "Migrations by outcome: planned, applied, failed, stale, discarded or trimmed.");
        _duration = meter.CreateHistogram<double>("orvano.db.migration.duration", unit: "s", description: "Time of one apply's statements, by outcome.");
    }

    public void Counted(string outcome, long count = 1) => _migrations.Add(count, new KeyValuePair<string, object?>("outcome", outcome));

    public void Ran(string outcome, TimeSpan duration) => _duration.Record(duration.TotalSeconds, new KeyValuePair<string, object?>("outcome", outcome));
}
