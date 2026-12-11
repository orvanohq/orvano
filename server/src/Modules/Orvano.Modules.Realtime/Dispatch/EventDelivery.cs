using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Events;
using Orvano.Modules.Realtime.Channels;
using Orvano.Modules.Realtime.Connections;
using Orvano.Modules.Realtime.Protocol;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Realtime;

namespace Orvano.Modules.Realtime.Dispatch;

/// <summary>The row event types realtime delivers (spec 0042, AC-6).</summary>
internal static class RowEvents
{
    public const string LeftType = "db.row.left";

    public static IReadOnlySet<string> Types { get; } = new HashSet<string>(StringComparer.Ordinal) { RowCreated.Type, RowUpdated.Type, RowDeleted.Type };
}

/// <summary>The file event types the <c>storage.{bucket}</c> channel delivers (spec 0042, AC-14).</summary>
internal static class FileEvents
{
    /// <summary>Sent in place of <c>storage.file.updated</c> to a subscriber that could read the file before an owner move and cannot after it (spec 0043, AC-16).</summary>
    public const string LeftType = "storage.file.left";

    public static IReadOnlySet<string> Types { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        StoredFileCreated.Type, StoredFileUpdated.Type, StoredFileDeleted.Type,
    };
}

/// <summary>The bucket events that change what a <c>storage.{bucket}</c> channel may see (spec 0042, AC-14).</summary>
internal static class BucketEvents
{
    public static IReadOnlySet<string> Types { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        BucketCreated.Type, BucketUpdated.Type, BucketDeleted.Type,
    };

    /// <summary>The bucket name a bucket event carries, or null.</summary>
    public static string? NameOf(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString()
            : null;
}

/// <summary>The event types the <c>account</c> channel delivers to its user (spec 0042, AC-10).</summary>
internal static class AccountEvents
{
    public static IReadOnlySet<string> Types { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        UserUpdated.Type, UserEmailVerified.Type, UserPasswordChanged.Type, UserIdentityLinked.Type, UserIdentityRemoved.Type,
        UserSessionCreated.Type, UserSessionEnded.Type,
    };

    public static bool IsSessionEvent(string type) => type is UserSessionCreated.Type or UserSessionEnded.Type;
}

/// <summary>One connection's share of an event: the subscriptions it matched and the event body to wrap for them.</summary>
/// <param name="Connection">The connection.</param>
/// <param name="Subscriptions">Its matching subscriptions.</param>
/// <param name="Body">The serialized <c>event</c> object.</param>
internal readonly record struct PlannedFrame(RealtimeConnection Connection, IReadOnlyList<Subscription> Subscriptions, byte[] Body);

/// <summary>One built <c>event</c> object and its serialized bytes.</summary>
/// <param name="Event">The event as the socket sends it.</param>
/// <param name="Bytes">Its JSON.</param>
internal readonly record struct BuiltEvent(RealtimeEvent Event, byte[] Bytes);

/// <summary>An event as the inspector shows it (spec 0050): the bypass body, its channels, and what the channel filter matches on.</summary>
/// <param name="Body">The event and its JSON, exactly as a server key's socket gets it.</param>
/// <param name="Channels">The channels that would carry it.</param>
/// <param name="Table">The table, for a row event.</param>
/// <param name="RowId">The row's ID, for a row event whose row has a UUID <c>id</c>.</param>
/// <param name="Bucket">The bucket, for a file event.</param>
internal sealed record InspectedEvent(BuiltEvent Body, IReadOnlyList<string> Channels, string? Table, Guid? RowId, string? Bucket);

/// <summary>
/// Checks one event against the candidate subscriptions and builds one frame body per connection (spec 0042,
/// "Permission check"). The same matcher serves live delivery (candidates from the project's index, each connection's
/// own caller) and a resume's replay (spec 0046: the connection's own subscriptions and the caller as of the replay),
/// so the two can never check differently. Every body is built once per event; the per connection frame only wraps it.
/// </summary>
internal sealed class EventDelivery(IOptions<RealtimeOptions> options, RealtimeMetrics metrics)
{
    /// <summary>A row event, live: to every subscription of the project's index whose connection joined before it.</summary>
    public void DeliverRow(ProjectEntry entry, ProjectRules rules, RecordedEvent recorded) =>
        Send(PlanRow(rules, recorded, key => Lookup(entry, key), Live(recorded.Position)), recorded.Position, "db");

    /// <summary>A file event, live.</summary>
    public void DeliverFile(ProjectEntry entry, ProjectRules rules, RecordedEvent recorded) =>
        Send(PlanFile(rules, recorded, key => Lookup(entry, key), Live(recorded.Position)), recorded.Position, "storage");

    /// <summary>An account event, live: to the <c>account</c> subscriptions of its user only.</summary>
    public void DeliverAccount(ProjectEntry entry, RecordedEvent recorded) =>
        Send(PlanAccount(recorded, key => Lookup(entry, key), connection => connection.Caller), recorded.Position, "account");

    /// <summary>
    /// A row event: the permission check, then the filter, then <c>db.row.left</c> for an owner move. <paramref name="callerOf"/>
    /// answers the caller to check a candidate with, or null to skip it.
    /// </summary>
    public List<PlannedFrame> PlanRow(ProjectRules rules, RecordedEvent recorded, Func<string, ImmutableArray<SubscriptionRef>> candidatesOf, Func<SubscriptionRef, ConnectionCaller?> callerOf)
    {
        var envelope = recorded.Event;
        var payload = envelope.Payload;
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("table", out var tableElement) || tableElement.GetString() is not { } table
            || !payload.TryGetProperty("row", out var row) || row.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var rowId = row.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
            && Guid.TryParse(idElement.GetString(), out var parsedId) ? parsedId : (Guid?)null;
        var candidates = candidatesOf(ChannelKeys.Table(table));
        if (rowId is { } id)
        {
            candidates = candidates.AddRange(candidatesOf(ChannelKeys.Row(table, id)));
        }

        if (candidates.IsEmpty)
        {
            return [];
        }

        rules.Tables.TryGetValue(table, out var tableRules);
        var ownerKnown = TryOwner(row, "owner_id", out var owner);
        var isUpdate = envelope.Type == RowUpdated.Type;
        var oldOwnerKnown = false;
        Guid? oldOwner = null;
        if (isUpdate && payload.TryGetProperty("old_owner_id", out var oldOwnerElement))
        {
            oldOwnerKnown = TryOwnerValue(oldOwnerElement, out oldOwner);
        }

        var moved = isUpdate && ownerKnown && oldOwnerKnown && oldOwner != owner;
        var accepted = new Dictionary<RealtimeConnection, List<Subscription>>();
        var left = new Dictionary<RealtimeConnection, List<Subscription>>();
        foreach (var candidate in candidates)
        {
            var subscription = candidate.Subscription;
            if (subscription.Name.RowId is { } wanted && wanted != rowId)
            {
                continue;
            }

            if (callerOf(candidate) is not { } caller)
            {
                continue;
            }

            var permission = caller.Permission;
            var canRead = permission.Bypass || (ownerKnown && tableRules is not null && tableRules.CanRead(permission, owner));
            if (canRead)
            {
                if (subscription.Filter is null || subscription.Filter.Matches(row))
                {
                    Add(accepted, candidate);
                }
                else
                {
                    metrics.Refused("filter");
                }
            }
            else if (moved && tableRules is not null && tableRules.CanRead(permission, oldOwner))
            {
                Add(left, candidate);
            }
            else
            {
                metrics.Refused("rules");
            }
        }

        var frames = new List<PlannedFrame>();
        if (accepted.Count > 0)
        {
            Plan(frames, accepted, RowBody(envelope, table, row, recorded.Event.Type));
        }

        if (left.Count > 0)
        {
            Plan(frames, left, Body(envelope, RowEvents.LeftType, EventTopic.Of(RowEvents.LeftType, table), ShortRow(table, row), truncated: null));
        }

        return frames;
    }

    /// <summary>
    /// A file event, to the subscriptions on its bucket (the envelope's <c>resource</c>) whose caller may read the file
    /// under the bucket's rules. Created sends <c>{file}</c>, updated <c>{file, content_replaced}</c> (never the old
    /// owner), deleted only <c>{file_id, bucket, bucket_id}</c>. An owner move sends <c>storage.file.left</c> with
    /// <c>{file_id, bucket, bucket_id}</c> instead to a subscriber that could read the file under its old owner and cannot
    /// under its new one (spec 0043, AC-16), as <c>db.row.left</c> does for rows.
    /// </summary>
    public List<PlannedFrame> PlanFile(ProjectRules rules, RecordedEvent recorded, Func<string, ImmutableArray<SubscriptionRef>> candidatesOf, Func<SubscriptionRef, ConnectionCaller?> callerOf)
    {
        var envelope = recorded.Event;
        var payload = envelope.Payload;
        if (envelope.Resource is not { } bucket
            || payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("file", out var file) || file.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var candidates = candidatesOf(ChannelKeys.Storage(bucket));
        if (candidates.IsEmpty)
        {
            return [];
        }

        rules.Buckets.TryGetValue(bucket, out var bucketRules);
        var ownerKnown = TryOwner(file, "owner_id", out var owner);
        var oldOwnerKnown = false;
        Guid? oldOwner = null;
        if (envelope.Type == StoredFileUpdated.Type && payload.TryGetProperty("old_owner_id", out var oldOwnerElement))
        {
            oldOwnerKnown = TryOwnerValue(oldOwnerElement, out oldOwner);
        }

        var moved = ownerKnown && oldOwnerKnown && oldOwner != owner;
        var accepted = new Dictionary<RealtimeConnection, List<Subscription>>();
        var left = new Dictionary<RealtimeConnection, List<Subscription>>();
        foreach (var candidate in candidates)
        {
            if (callerOf(candidate) is not { } caller)
            {
                continue;
            }

            var permission = caller.Permission;
            if (permission.Bypass || (ownerKnown && bucketRules is not null && bucketRules.CanRead(permission, owner)))
            {
                Add(accepted, candidate);
            }
            else if (moved && bucketRules is not null && bucketRules.CanRead(permission, oldOwner))
            {
                Add(left, candidate);
            }
            else
            {
                metrics.Refused("rules");
            }
        }

        var frames = new List<PlannedFrame>();
        if (accepted.Count > 0)
        {
            Plan(frames, accepted, FileBody(envelope, bucket, file));
        }

        if (left.Count > 0)
        {
            Plan(frames, left, Body(envelope, FileEvents.LeftType, EventTopic.Of(FileEvents.LeftType, bucket), ShortFile(bucket, file), truncated: null));
        }

        return frames;
    }

    /// <summary>An account event, to the <c>account</c> subscriptions of its user whose caller is that user.</summary>
    public static List<PlannedFrame> PlanAccount(RecordedEvent recorded, Func<string, ImmutableArray<SubscriptionRef>> candidatesOf, Func<RealtimeConnection, ConnectionCaller?> callerOf)
    {
        var envelope = recorded.Event;
        var payload = envelope.Payload;
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("user_id", out var userElement)
            || !UserId.TryParse(userElement.GetString(), null, out var user))
        {
            return [];
        }

        var subscribers = candidatesOf(ChannelKeys.Account(user.Value));
        if (subscribers.IsEmpty)
        {
            return [];
        }

        var session = AccountEvents.IsSessionEvent(envelope.Type);
        var shared = session ? null : Body(envelope, envelope.Type, EventTopic.Of(envelope.Type, envelope.Resource), payload, truncated: null);
        var frames = new List<PlannedFrame>();
        foreach (var group in subscribers.GroupBy(r => r.Connection))
        {
            var connection = group.Key;
            if (callerOf(connection) is not { } caller || caller.UserId != user)
            {
                continue;
            }

            var body = shared ?? Body(envelope, envelope.Type, EventTopic.Of(envelope.Type, envelope.Resource), SessionData(payload, caller.SessionId), truncated: null);
            frames.Add(new PlannedFrame(connection, [.. group.Select(r => r.Subscription)], body));
        }

        return frames;
    }

    /// <summary>
    /// An event as a bypass subscriber of its channel receives it (spec 0050, AC-4): the same bodies the socket sends a
    /// server key, built by the same code, with the channels that would carry it. Null for a type realtime does not
    /// deliver, or a payload that lacks what its type promises (the dispatcher skips those too).
    /// </summary>
    public InspectedEvent? InspectBody(RecordedEvent recorded)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        var envelope = recorded.Event;
        var payload = envelope.Payload;
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (RowEvents.Types.Contains(envelope.Type))
        {
            if (!payload.TryGetProperty("table", out var tableElement) || tableElement.ValueKind != JsonValueKind.String || tableElement.GetString() is not { } table
                || !payload.TryGetProperty("row", out var row) || row.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var rowId = row.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                && Guid.TryParse(idElement.GetString(), out var parsedId) ? parsedId : (Guid?)null;
            string[] channels = rowId is { } id ? ["db." + table, "db." + table + "." + id.ToString("D")] : ["db." + table];
            return new InspectedEvent(RowEvent(envelope, table, row, envelope.Type), channels, table, rowId, null);
        }

        if (FileEvents.Types.Contains(envelope.Type))
        {
            if (envelope.Resource is not { } bucket || !payload.TryGetProperty("file", out var file) || file.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return new InspectedEvent(FileEvent(envelope, bucket, file), ["storage." + bucket], null, null, bucket);
        }

        if (AccountEvents.Types.Contains(envelope.Type))
        {
            if (!payload.TryGetProperty("user_id", out var userElement) || userElement.ValueKind != JsonValueKind.String
                || !UserId.TryParse(userElement.GetString(), null, out _))
            {
                return null;
            }

            var data = AccountEvents.IsSessionEvent(envelope.Type) ? WithoutSession(payload) : payload;
            return new InspectedEvent(Build(envelope, envelope.Type, EventTopic.Of(envelope.Type, envelope.Resource), data, truncated: null), ["account"], null, null, null);
        }

        return null;
    }

    private static ImmutableArray<SubscriptionRef> Lookup(ProjectEntry entry, string key) =>
        entry.Index.TryGetValue(key, out var refs) ? refs : [];

    // Live: a candidate's own caller, when its connection is ready and joined before the event.
    private static Func<SubscriptionRef, ConnectionCaller?> Live(long position) =>
        candidate => candidate.Connection.Accepts(position) ? candidate.Connection.Caller : null;

    private void Send(List<PlannedFrame> frames, long position, string channel)
    {
        foreach (var frame in frames)
        {
            if (frame.Connection.Deliver(position, frame.Subscriptions, frame.Body))
            {
                metrics.Delivered(channel);
            }
        }
    }

    private static void Plan(List<PlannedFrame> frames, Dictionary<RealtimeConnection, List<Subscription>> groups, byte[] body)
    {
        foreach (var (connection, subscriptions) in groups)
        {
            frames.Add(new PlannedFrame(connection, subscriptions, body));
        }
    }

    private byte[] RowBody(EventEnvelope envelope, string table, JsonElement row, string type) => RowEvent(envelope, table, row, type).Bytes;

    private byte[] FileBody(EventEnvelope envelope, string bucket, JsonElement file) => FileEvent(envelope, bucket, file).Bytes;

    // created {table,row}; updated {table,row,changed}; deleted {table,row:{id}}; over MaxEventBytes the short form.
    private BuiltEvent RowEvent(EventEnvelope envelope, string table, JsonElement row, string type)
    {
        var topic = EventTopic.Of(type, envelope.Resource);
        if (type == RowDeleted.Type)
        {
            return Build(envelope, type, topic, ShortRow(table, row), truncated: null);
        }

        var data = WriteObject(writer =>
        {
            writer.WriteString("table", table);
            writer.WritePropertyName("row");
            row.WriteTo(writer);
            if (type == RowUpdated.Type && envelope.Payload.TryGetProperty("changed", out var changed))
            {
                writer.WritePropertyName("changed");
                changed.WriteTo(writer);
            }
        });
        var built = Build(envelope, type, topic, data, truncated: null);
        return built.Bytes.Length <= options.Value.MaxEventBytes ? built : Build(envelope, type, topic, ShortRow(table, row), truncated: true);
    }

    private BuiltEvent FileEvent(EventEnvelope envelope, string bucket, JsonElement file)
    {
        var type = envelope.Type;
        var topic = EventTopic.Of(type, bucket);
        if (type == StoredFileDeleted.Type)
        {
            return Build(envelope, type, topic, ShortFile(bucket, file), truncated: null);
        }

        var data = WriteObject(writer =>
        {
            writer.WritePropertyName("file");
            file.WriteTo(writer);
            if (type == StoredFileUpdated.Type && envelope.Payload.TryGetProperty("content_replaced", out var replaced))
            {
                writer.WritePropertyName("content_replaced");
                replaced.WriteTo(writer);
            }
        });
        var built = Build(envelope, type, topic, data, truncated: null);
        return built.Bytes.Length <= options.Value.MaxEventBytes ? built : Build(envelope, type, topic, ShortFile(bucket, file), truncated: true);
    }

    // A deleted or cut file event: only which file of which bucket.
    private static JsonElement ShortFile(string bucket, JsonElement file) => WriteObject(writer =>
    {
        if (file.TryGetProperty("id", out var id))
        {
            writer.WritePropertyName("file_id");
            id.WriteTo(writer);
        }

        writer.WriteString("bucket", bucket);
        if (file.TryGetProperty("bucket_id", out var bucketId))
        {
            writer.WritePropertyName("bucket_id");
            bucketId.WriteTo(writer);
        }
    });

    private static byte[] Body(EventEnvelope envelope, string type, string topic, JsonElement data, bool? truncated) =>
        Build(envelope, type, topic, data, truncated).Bytes;

    private static BuiltEvent Build(EventEnvelope envelope, string type, string topic, JsonElement data, bool? truncated)
    {
        var message = new RealtimeEvent(envelope.Id, type, topic, envelope.OccurredAt, data, truncated);
        return new BuiltEvent(message, ServerFrames.EventBody(message));
    }

    // An account event for the inspector: every field but session_id, and no current, which only a connection has.
    private static JsonElement WithoutSession(JsonElement payload) => WriteObject(writer =>
    {
        foreach (var property in payload.EnumerateObject())
        {
            if (!property.NameEquals("session_id"))
            {
                property.WriteTo(writer);
            }
        }
    });

    private static JsonElement ShortRow(string table, JsonElement row) => WriteObject(writer =>
    {
        writer.WriteString("table", table);
        writer.WriteStartObject("row");
        if (row.TryGetProperty("id", out var id))
        {
            writer.WritePropertyName("id");
            id.WriteTo(writer);
        }

        writer.WriteEndObject();
    });

    // A session event's data: every field but session_id, plus current (AC-10).
    private static JsonElement SessionData(JsonElement payload, UserSessionId? connectionSession) => WriteObject(writer =>
    {
        var current = false;
        foreach (var property in payload.EnumerateObject())
        {
            if (property.NameEquals("session_id"))
            {
                current = connectionSession is { } mine && UserSessionId.TryParse(property.Value.GetString(), null, out var theirs) && theirs == mine;
                continue;
            }

            property.WriteTo(writer);
        }

        writer.WriteBoolean("current", current);
    });

    private static JsonElement WriteObject(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static void Add(Dictionary<RealtimeConnection, List<Subscription>> groups, SubscriptionRef candidate)
    {
        if (!groups.TryGetValue(candidate.Connection, out var list))
        {
            list = [];
            groups[candidate.Connection] = list;
        }

        list.Add(candidate.Subscription);
    }

    // The row's owner: a JSON null or missing key is no owner; anything that does not parse refuses (never throws).
    private static bool TryOwner(JsonElement row, string name, out Guid? owner)
    {
        if (!row.TryGetProperty(name, out var element))
        {
            owner = null;
            return true;
        }

        return TryOwnerValue(element, out owner);
    }

    private static bool TryOwnerValue(JsonElement element, out Guid? owner)
    {
        owner = null;
        if (element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.String && UserId.TryParse(element.GetString(), null, out var user))
        {
            owner = user.Value;
            return true;
        }

        return false;
    }
}
