using System.Diagnostics.Metrics;

namespace Orvano.Modules.Realtime;

/// <summary>
/// The instruments on the <c>Orvano.Realtime</c> meter (spec 0042, "Observability"). Tags are fixed names (caller
/// kinds, channel kinds, close codes), never a client's text.
/// </summary>
internal sealed class RealtimeMetrics
{
    public const string MeterName = "Orvano.Realtime";

    private readonly UpDownCounter<long> _connections;
    private readonly UpDownCounter<long> _subscriptions;
    private readonly Counter<long> _delivered;
    private readonly Counter<long> _refused;
    private readonly Counter<long> _closes;
    private readonly Histogram<double> _dispatchDuration;
    private long _lag;

    public RealtimeMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _connections = meter.CreateUpDownCounter<long>("orvano.realtime.connections", description: "Open realtime connections, by caller kind (pending before auth).");
        _subscriptions = meter.CreateUpDownCounter<long>("orvano.realtime.subscriptions", description: "Live subscriptions, by channel kind: db, db_row, storage or account.");
        _delivered = meter.CreateCounter<long>("orvano.realtime.events.delivered", description: "Event frames sent, by channel kind.");
        _refused = meter.CreateCounter<long>("orvano.realtime.events.refused", description: "Candidate deliveries refused, by reason: rules or filter.");
        _closes = meter.CreateCounter<long>("orvano.realtime.closes", description: "Connections closed, by close code.");
        _dispatchDuration = meter.CreateHistogram<double>("orvano.realtime.dispatch.duration", unit: "ms", description: "How long one dispatcher round takes.");
        meter.CreateObservableGauge("orvano.realtime.dispatch.lag", () => Interlocked.Read(ref _lag), description: "The log head minus the dispatcher's position, in events.");
    }

    public void Connected(string caller) => _connections.Add(1, new KeyValuePair<string, object?>("caller", caller));

    public void Disconnected(string caller) => _connections.Add(-1, new KeyValuePair<string, object?>("caller", caller));

    public void Subscribed(string channel) => _subscriptions.Add(1, new KeyValuePair<string, object?>("channel", channel));

    public void Unsubscribed(string channel) => _subscriptions.Add(-1, new KeyValuePair<string, object?>("channel", channel));

    public void Delivered(string channel) => _delivered.Add(1, new KeyValuePair<string, object?>("channel", channel));

    public void Refused(string reason) => _refused.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void Closed(int code) => _closes.Add(1, new KeyValuePair<string, object?>("code", code));

    public void Dispatched(TimeSpan elapsed) => _dispatchDuration.Record(elapsed.TotalMilliseconds);

    public void Lag(long events) => Interlocked.Exchange(ref _lag, Math.Max(0, events));
}
