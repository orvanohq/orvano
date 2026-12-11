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
    private readonly Counter<long> _roomMessages;
    private readonly Counter<long> _roomFrames;
    private readonly Counter<long> _resumes;
    private readonly Counter<long> _replayed;
    private readonly Histogram<double> _resumeDuration;
    private readonly Counter<long> _inspectorReads;
    private readonly Counter<long> _inspectorEvents;
    private long _lag;
    private Func<(long Members, long Rooms)>? _rooms;

    public RealtimeMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _connections = meter.CreateUpDownCounter<long>("orvano.realtime.connections", description: "Open realtime connections, by caller kind (pending before auth).");
        _subscriptions = meter.CreateUpDownCounter<long>("orvano.realtime.subscriptions", description: "Live subscriptions, by channel kind: db, db_row, storage, account, presence or broadcast.");
        _delivered = meter.CreateCounter<long>("orvano.realtime.events.delivered", description: "Event frames sent, by channel kind.");
        _refused = meter.CreateCounter<long>("orvano.realtime.events.refused", description: "Candidate deliveries refused, by reason: rules or filter.");
        _closes = meter.CreateCounter<long>("orvano.realtime.closes", description: "Connections closed, by close code.");
        _dispatchDuration = meter.CreateHistogram<double>("orvano.realtime.dispatch.duration", unit: "ms", description: "How long one dispatcher round takes.");
        meter.CreateObservableGauge("orvano.realtime.dispatch.lag", () => Interlocked.Read(ref _lag), description: "The log head minus the dispatcher's position, in events.");
        _roomMessages = meter.CreateCounter<long>("orvano.realtime.room_messages", description: "Presence and broadcast messages received, by kind and result: sent, invalid, forbidden, too_large, rate_limited or full.");
        _roomFrames = meter.CreateCounter<long>("orvano.realtime.room_frames", description: "Presence and broadcast frames queued to recipients, by kind.");
        _resumes = meter.CreateCounter<long>("orvano.realtime.resumes", description: "Resumes answered, by outcome: complete, invalid, expired, changed or unavailable.");
        _replayed = meter.CreateCounter<long>("orvano.realtime.events.replayed", description: "Event frames sent by resumes.");
        _resumeDuration = meter.CreateHistogram<double>("orvano.realtime.resume.duration", unit: "s", description: "How long one resume takes, from the message to resumed.");
        _inspectorReads = meter.CreateCounter<long>("orvano.realtime.inspector.reads", description: "Live event inspector reads (spec 0050), by outcome: ok, gap, busy, expired or invalid.");
        _inspectorEvents = meter.CreateCounter<long>("orvano.realtime.inspector.events", description: "Events the live event inspector returned.");
        meter.CreateObservableGauge("orvano.realtime.presence.members", () => _rooms?.Invoke().Members ?? 0, description: "Presence members on this process.");
        meter.CreateObservableGauge("orvano.realtime.rooms", () => _rooms?.Invoke().Rooms ?? 0, description: "Rooms with at least one presence or broadcast subscriber on this process.");
    }

    /// <summary>Where the room gauges read from: the connection registry's project entries.</summary>
    public void ObserveRooms(Func<(long Members, long Rooms)> rooms) => _rooms = rooms;

    public void RoomMessage(string kind, string result) =>
        _roomMessages.Add(1, new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("result", result));

    public void RoomFrame(string kind) => _roomFrames.Add(1, new KeyValuePair<string, object?>("kind", kind));

    public void Connected(string caller) => _connections.Add(1, new KeyValuePair<string, object?>("caller", caller));

    public void Disconnected(string caller) => _connections.Add(-1, new KeyValuePair<string, object?>("caller", caller));

    public void Subscribed(string channel) => _subscriptions.Add(1, new KeyValuePair<string, object?>("channel", channel));

    public void Unsubscribed(string channel) => _subscriptions.Add(-1, new KeyValuePair<string, object?>("channel", channel));

    public void Delivered(string channel) => _delivered.Add(1, new KeyValuePair<string, object?>("channel", channel));

    public void Refused(string reason) => _refused.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void Closed(int code) => _closes.Add(1, new KeyValuePair<string, object?>("code", code));

    public void Dispatched(TimeSpan elapsed) => _dispatchDuration.Record(elapsed.TotalMilliseconds);

    public void Resumed(string outcome, int replayed, TimeSpan elapsed)
    {
        _resumes.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        if (replayed > 0)
        {
            _replayed.Add(replayed);
        }

        _resumeDuration.Record(elapsed.TotalSeconds);
    }

    public void InspectorRead(string outcome, int events)
    {
        _inspectorReads.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        if (events > 0)
        {
            _inspectorEvents.Add(events);
        }
    }

    public void Lag(long events) => Interlocked.Exchange(ref _lag, Math.Max(0, events));
}
