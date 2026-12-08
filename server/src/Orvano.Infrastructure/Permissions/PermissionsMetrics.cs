using System.Diagnostics.Metrics;

namespace Orvano.Infrastructure.Permissions;

/// <summary>The instruments on the <c>Orvano.Permissions</c> meter (spec 0030, "Observability").</summary>
internal sealed class PermissionsMetrics
{
    public const string MeterName = "Orvano.Permissions";

    private readonly Counter<long> _transactions;

    public PermissionsMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _transactions = meter.CreateCounter<long>("orvano.permissions.transactions", description: "Tenant transactions begun for a caller, by access (rules or bypass) and caller type.");
    }

    public void Began(bool bypass, string caller) => _transactions.Add(1,
        new KeyValuePair<string, object?>("access", bypass ? "bypass" : "rules"),
        new KeyValuePair<string, object?>("caller", caller));
}
