using System.Text.Json;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Realtime;

namespace Orvano.Infrastructure.Events;

/// <summary>One built <c>event</c> object and its serialized bytes.</summary>
/// <param name="Event">The event as realtime and webhooks send it.</param>
/// <param name="Bytes">Its JSON, UTF-8 with no BOM.</param>
public readonly record struct BuiltEvent(RealtimeEvent Event, byte[] Bytes);

/// <summary>
/// The one builder of the event object a server key receives (specs 0042, 0050 and 0057): <c>{id, type, topic,
/// occurred_at, data}</c> plus <c>truncated</c> when cut. Realtime's socket, the live event inspector and webhooks all
/// call it, so the three can never send a different shape for the same event.
/// </summary>
public static class EventBodies
{
    /// <summary>The row event types (spec 0042, AC-6).</summary>
    public static IReadOnlySet<string> RowTypes { get; } = new HashSet<string>(StringComparer.Ordinal) { RowCreated.Type, RowUpdated.Type, RowDeleted.Type };

    /// <summary>The file event types (spec 0042, AC-14).</summary>
    public static IReadOnlySet<string> FileTypes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        StoredFileCreated.Type, StoredFileUpdated.Type, StoredFileDeleted.Type,
    };

    /// <summary>The event types the realtime <c>account</c> channel carries (spec 0042, AC-10).</summary>
    public static IReadOnlySet<string> AccountTypes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        UserUpdated.Type, UserEmailVerified.Type, UserPasswordChanged.Type, UserIdentityLinked.Type, UserIdentityRemoved.Type,
        UserSessionCreated.Type, UserSessionEnded.Type,
    };

    /// <summary>True for the two session events, whose <c>session_id</c> only its own connection may see.</summary>
    public static bool IsSessionEvent(string type) => type is UserSessionCreated.Type or UserSessionEnded.Type;

    /// <summary>
    /// The body a bypass caller gets for any event, or null when the payload lacks what its type promises. Rows and
    /// files take their realtime forms, cut to the short form past <paramref name="maxBytes"/>; account events drop
    /// <c>session_id</c> (the inspector form); every other type carries its payload as <c>data</c>, or <c>{}</c> with
    /// <c>truncated</c> past <paramref name="maxBytes"/> (spec 0057, AC-11).
    /// </summary>
    public static BuiltEvent? ServerBody(EventEnvelope envelope, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var payload = envelope.Payload;
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (RowTypes.Contains(envelope.Type))
        {
            return TryRow(payload, out var table, out var row) ? RowEvent(envelope, table, row, envelope.Type, maxBytes) : null;
        }

        if (FileTypes.Contains(envelope.Type))
        {
            return envelope.Resource is { } bucket && payload.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.Object
                ? FileEvent(envelope, bucket, file, maxBytes)
                : null;
        }

        var data = IsSessionEvent(envelope.Type) ? WithoutSession(payload) : payload;
        var topic = EventTopic.Of(envelope.Type, envelope.Resource);
        var built = Build(envelope, envelope.Type, topic, data, truncated: null);
        return built.Bytes.Length <= maxBytes ? built : Build(envelope, envelope.Type, topic, WriteObject(_ => { }), truncated: true);
    }

    /// <summary>A row event's table and row, when the payload holds both.</summary>
    public static bool TryRow(JsonElement payload, out string table, out JsonElement row)
    {
        table = "";
        row = default;
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("table", out var tableElement) || tableElement.ValueKind != JsonValueKind.String || tableElement.GetString() is not { } name
            || !payload.TryGetProperty("row", out var rowElement) || rowElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        table = name;
        row = rowElement;
        return true;
    }

    /// <summary>
    /// A row event: created <c>{table, row}</c>, updated <c>{table, row, changed}</c>, deleted <c>{table, row: {id}}</c>,
    /// each with the payload's <c>database</c> and <c>database_id</c> (spec 0094, AC-15); past <paramref name="maxBytes"/>
    /// the short form with <c>truncated</c>.
    /// </summary>
    public static BuiltEvent RowEvent(EventEnvelope envelope, string table, JsonElement row, string type, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var topic = EventTopic.Of(type, envelope.Resource);
        if (type == RowDeleted.Type)
        {
            return Build(envelope, type, topic, ShortRow(table, row, envelope.Payload), truncated: null);
        }

        var data = WriteObject(writer =>
        {
            writer.WriteString("table", table);
            WriteDatabase(writer, envelope.Payload);
            writer.WritePropertyName("row");
            row.WriteTo(writer);
            if (type == RowUpdated.Type && envelope.Payload.TryGetProperty("changed", out var changed))
            {
                writer.WritePropertyName("changed");
                changed.WriteTo(writer);
            }
        });
        var built = Build(envelope, type, topic, data, truncated: null);
        return built.Bytes.Length <= maxBytes ? built : Build(envelope, type, topic, ShortRow(table, row, envelope.Payload), truncated: true);
    }

    // The row's database by name and ID (spec 0094, AC-15), copied from the event's payload.
    private static void WriteDatabase(Utf8JsonWriter writer, JsonElement payload)
    {
        foreach (var name in (ReadOnlySpan<string>)["database", "database_id"])
        {
            if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                writer.WriteString(name, value.GetString());
            }
        }
    }

    /// <summary>
    /// A file event: created <c>{file}</c>, updated <c>{file, content_replaced}</c> (never the old owner), deleted
    /// <c>{file_id, bucket, bucket_id}</c>; past <paramref name="maxBytes"/> the short form with <c>truncated</c>.
    /// </summary>
    public static BuiltEvent FileEvent(EventEnvelope envelope, string bucket, JsonElement file, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(envelope);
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
        return built.Bytes.Length <= maxBytes ? built : Build(envelope, type, topic, ShortFile(bucket, file), truncated: true);
    }

    /// <summary>A deleted or cut file event's data: only which file of which bucket.</summary>
    public static JsonElement ShortFile(string bucket, JsonElement file) => WriteObject(writer =>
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

    /// <summary>A deleted or cut row event's data: the table and the row's <c>id</c> only.</summary>
    public static JsonElement ShortRow(string table, JsonElement row, JsonElement payload) => WriteObject(writer =>
    {
        writer.WriteString("table", table);
        WriteDatabase(writer, payload);
        writer.WriteStartObject("row");
        if (row.TryGetProperty("id", out var id))
        {
            writer.WritePropertyName("id");
            id.WriteTo(writer);
        }

        writer.WriteEndObject();
    });

    /// <summary>An account event's payload without <c>session_id</c>, as the inspector and webhooks show it.</summary>
    public static JsonElement WithoutSession(JsonElement payload) => WriteObject(writer =>
    {
        foreach (var property in payload.EnumerateObject())
        {
            if (!property.NameEquals("session_id"))
            {
                property.WriteTo(writer);
            }
        }
    });

    /// <summary>Wraps <paramref name="data"/> into the event object and serializes it once.</summary>
    public static BuiltEvent Build(EventEnvelope envelope, string type, string topic, JsonElement data, bool? truncated)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var message = new RealtimeEvent(envelope.Id, type, topic, envelope.OccurredAt, data, truncated);
        return new BuiltEvent(message, Serialize(message));
    }

    /// <summary>The event object's JSON, with the same options realtime has always used.</summary>
    public static byte[] Serialize(RealtimeEvent message) => JsonSerializer.SerializeToUtf8Bytes(message, OrvanoJsonContext.Default.RealtimeEvent);

    /// <summary>Writes one JSON object and returns it as a detached element.</summary>
    public static JsonElement WriteObject(Action<Utf8JsonWriter> write)
    {
        ArgumentNullException.ThrowIfNull(write);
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
}
