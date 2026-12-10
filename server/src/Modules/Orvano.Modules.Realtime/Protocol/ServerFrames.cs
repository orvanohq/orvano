using System.Text.Json;
using Orvano.Modules.Realtime.Connections;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Realtime;

namespace Orvano.Modules.Realtime.Protocol;

/// <summary>Writes the server's messages as UTF-8 JSON frames (spec 0042, "Protocol"), through the Wire JSON context.</summary>
internal static class ServerFrames
{
    public static byte[] Ready(ConnectionCaller caller, RealtimeOptions options, string cursor) => JsonSerializer.SerializeToUtf8Bytes(
        new RealtimeReady("ready", new RealtimeCallerInfo(caller.KindName, caller.UserId), caller.ExpiresAt,
            new RealtimeLimits(options.MaxSubscriptions, options.MaxMessageBytes, options.MaxMessagesPerWindow, RealtimeProtocol.WindowSeconds,
                options.MaxPresenceStateBytes, options.MaxBroadcastBytes, options.MaxRoomSendsPerWindow), cursor),
        OrvanoJsonContext.Default.RealtimeReady);

    public static byte[] Subscribed(string id, string channel) =>
        JsonSerializer.SerializeToUtf8Bytes(new RealtimeSubscribed("subscribed", id, channel), OrvanoJsonContext.Default.RealtimeSubscribed);

    public static byte[] Unsubscribed(string id, string reason) =>
        JsonSerializer.SerializeToUtf8Bytes(new RealtimeUnsubscribed("unsubscribed", id, reason), OrvanoJsonContext.Default.RealtimeUnsubscribed);

    public static byte[] Pong(string cursor) => JsonSerializer.SerializeToUtf8Bytes(new RealtimePong("pong", cursor), OrvanoJsonContext.Default.RealtimePong);

    /// <summary>The end of a resume's replay (spec 0046, AC-3).</summary>
    public static byte[] Resumed(string? reason, int replayed, string cursor) => JsonSerializer.SerializeToUtf8Bytes(
        new RealtimeResumed("resumed", reason is null, reason, replayed, cursor), OrvanoJsonContext.Default.RealtimeResumed);

    /// <summary>An error for one of the registered codes; the hint defaults to the code's own.</summary>
    public static byte[] Error(ErrorDefinition definition, string message, string? hint = null, string? id = null, string? field = null) =>
        Error(definition.Code, message, hint ?? definition.DefaultHint, id, field);

    public static byte[] Error(string code, string message, string? hint, string? id = null, string? field = null) =>
        JsonSerializer.SerializeToUtf8Bytes(new RealtimeError("error", code, message, hint, id, field), OrvanoJsonContext.Default.RealtimeError);

    /// <summary>The <c>event</c> object, serialized once per event and shared by every connection.</summary>
    public static byte[] EventBody(RealtimeEvent body) => JsonSerializer.SerializeToUtf8Bytes(body, OrvanoJsonContext.Default.RealtimeEvent);

    /// <summary>One connection's <c>event</c> frame: its matching subscription IDs and its cursor around the shared body.</summary>
    public static byte[] Event(IReadOnlyList<string> subscriptions, byte[] body, string cursor)
    {
        using var stream = new MemoryStream(body.Length + 128 + (subscriptions.Count * 16));
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "event");
            writer.WriteStartArray("subscriptions");
            foreach (var id in subscriptions)
            {
                writer.WriteStringValue(id);
            }

            writer.WriteEndArray();
            writer.WritePropertyName("event");
            writer.WriteRawValue(body, skipInputValidation: true);
            writer.WriteString("cursor", cursor);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }
}
