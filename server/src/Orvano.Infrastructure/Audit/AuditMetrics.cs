using System.Diagnostics.Metrics;

namespace Orvano.Infrastructure.Audit;

/// <summary>The instruments on the <c>Orvano.Audit</c> meter (spec 0014, "Observability").</summary>
internal sealed class AuditMetrics
{
    public const string MeterName = "Orvano.Audit";

    private readonly Counter<long> _trimmed;

    public AuditMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _trimmed = meter.CreateCounter<long>("orvano.audit.rows_trimmed", description: "Audit events removed by the retention trim.");
    }

    public void Trimmed(int rows) => _trimmed.Add(rows);
}
