using System.Text.Json;
using System.Text.Json.Serialization;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Realtime.Inspector;

/// <summary>A started live event inspector: the cursor to read with, and how to read.</summary>
/// <param name="Cursor">The cursor for the first read, at the log's head when the inspector started; null on a dry run, which starts nothing.</param>
/// <param name="OpenedAt">When this inspector started.</param>
/// <param name="ExpiresAt">When its cursors stop working (an hour after the start by default); start again after it.</param>
/// <param name="PollIntervalMs">How long to wait between reads that come back caught up, in milliseconds.</param>
/// <param name="MaxEvents">The most events one read returns.</param>
internal sealed record RealtimeInspectorSession(string? Cursor, DateTimeOffset OpenedAt, DateTimeOffset ExpiresAt, int PollIntervalMs, int MaxEvents);

/// <summary>One read of the live event inspector.</summary>
/// <param name="Events">The events after the cursor, oldest first.</param>
/// <param name="Cursor">The cursor for the next read.</param>
/// <param name="CaughtUp">True when the read reached the log's head; false means read again at once.</param>
/// <param name="Gap">True when events were skipped: the cursor was too old or its place was trimmed from the log. The cursor now points at the head.</param>
internal sealed record RealtimeInspectorPage(IReadOnlyList<RealtimeInspectorEvent> Events, string Cursor, bool CaughtUp, bool Gap);

/// <summary>An event as a server key subscribed to its channel receives it over the realtime socket.</summary>
/// <param name="Id">The event.</param>
/// <param name="Type">Its type, such as db.row.created.</param>
/// <param name="Topic">Its topic, such as db.default.notes.created.</param>
/// <param name="OccurredAt">When the change happened.</param>
/// <param name="Channels">The realtime channels that carry it: db.{database}.{table} and db.{database}.{table}.{row id}, storage.{bucket}, or account.</param>
/// <param name="Data">The event's data exactly as the socket sends it.</param>
/// <param name="Truncated">True when the data was cut to the row or file ID because the event was larger than Realtime:MaxEventBytes; left out otherwise.</param>
internal sealed record RealtimeInspectorEvent(
    EventId Id,
    string Type,
    string Topic,
    DateTimeOffset OccurredAt,
    IReadOnlyList<string> Channels,
    InspectorEventData Data,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Truncated);

/// <summary>An event's data: a JSON object whose shape depends on the event type.</summary>
[FreeFormObject]
[JsonConverter(typeof(InspectorEventDataConverter))]
internal sealed class InspectorEventData(JsonElement value)
{
    /// <summary>The JSON object.</summary>
    public JsonElement Value { get; } = value;
}

/// <summary>Writes <see cref="InspectorEventData"/> as its object.</summary>
internal sealed class InspectorEventDataConverter : JsonConverter<InspectorEventData>
{
    public override InspectorEventData Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = JsonElement.ParseValue(ref reader);
        return value.ValueKind == JsonValueKind.Object ? new InspectorEventData(value) : throw new JsonException("data is a JSON object.");
    }

    public override void Write(Utf8JsonWriter writer, InspectorEventData value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        value.Value.WriteTo(writer);
    }
}
