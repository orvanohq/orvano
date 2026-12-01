using System.Diagnostics.Metrics;

namespace Orvano.Infrastructure.Secrets;

/// <summary>
/// The instruments on the <c>Orvano.Secrets</c> meter (spec 0009, "Observability"). No instrument carries a secret, a
/// purpose's value or a context.
/// </summary>
public sealed class SecretsMetrics
{
    /// <summary>The meter name that service defaults export.</summary>
    public const string MeterName = "Orvano.Secrets";

    private readonly Counter<long> _operations;
    private readonly Counter<long> _created;
    private readonly Counter<long> _rewrapped;
    private long _stale;

    /// <summary>Creates the instruments.</summary>
    public SecretsMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _operations = meter.CreateCounter<long>("orvano.secrets.operations", description: "Protect and unprotect calls, by operation and outcome.");
        _created = meter.CreateCounter<long>("orvano.secrets.data_keys.created", description: "Data keys made, by scope.");
        _rewrapped = meter.CreateCounter<long>("orvano.secrets.data_keys.rewrapped", description: "Data keys rewrapped by the current master key.");
        meter.CreateObservableGauge("orvano.secrets.data_keys.stale", () => Interlocked.Read(ref _stale), description: "Data keys not wrapped by the current master key.");
    }

    internal void Operation(string operation, string outcome) =>
        _operations.Add(1, new KeyValuePair<string, object?>("operation", operation), new KeyValuePair<string, object?>("outcome", outcome));

    internal void Created(SecretScope scope) => _created.Add(1, new KeyValuePair<string, object?>("scope", scope.KindName));

    internal void Rewrapped(int count) => _rewrapped.Add(count);

    internal void Stale(long count) => Interlocked.Exchange(ref _stale, count);
}
