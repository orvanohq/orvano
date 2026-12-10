using System.Buffers;
using System.Text.Json;
using Orvano.Modules.Realtime.Connections;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Realtime.Rooms;

/// <summary>
/// Writes the <c>presence</c> and <c>broadcast</c> frames (spec 0044, "Protocol additions") by hand, so a state and a
/// payload are relayed exactly as the client sent them and never parsed or serialized again.
/// </summary>
internal static class RoomFrames
{
    public const string Sync = "sync";
    public const string Join = "join";
    public const string Update = "update";
    public const string Leave = "leave";

    private static readonly byte[] BroadcastHead = "{\"type\":\"broadcast\",\"id\":"u8.ToArray();

    /// <summary>A presence frame for one subscription; <c>self</c> marks the recipient's own member.</summary>
    public static byte[] Presence(string id, string room, string presenceEvent, IEnumerable<PresenceMember> members, RealtimeConnection recipient)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "presence");
            writer.WriteString("id", id);
            writer.WriteString("room", room);
            writer.WriteString("event", presenceEvent);
            writer.WriteStartArray("members");
            foreach (var member in members)
            {
                writer.WriteStartObject();
                writer.WriteString("key", member.Key);
                WriteCaller(writer, "caller", member.CallerType, member.UserId);
                writer.WritePropertyName("state");
                writer.WriteRawValue(member.State, skipInputValidation: true);
                if (ReferenceEquals(member.Connection, recipient))
                {
                    writer.WriteBoolean("self", true);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// The part of a broadcast frame every recipient shares, written once per send: from <c>"room"</c> to the closing
    /// brace, with the payload as received.
    /// </summary>
    public static byte[] BroadcastTail(string room, string broadcastEvent, ReadOnlySpan<byte> payload, string callerType, UserId? userId)
    {
        var buffer = new ArrayBufferWriter<byte>(payload.Length + 160);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("room", room);
            writer.WriteString("event", broadcastEvent);
            writer.WritePropertyName("payload");
            writer.WriteRawValue(payload, skipInputValidation: true);
            WriteCaller(writer, "from", callerType, userId);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan[1..].ToArray();
    }

    /// <summary>One recipient's broadcast frame: its subscription ID around the shared tail.</summary>
    public static byte[] Broadcast(string id, byte[] tail)
    {
        var encodedId = JsonEncodedText.Encode(id).EncodedUtf8Bytes;
        var frame = new byte[BroadcastHead.Length + encodedId.Length + 3 + tail.Length];
        var at = 0;
        BroadcastHead.CopyTo(frame, at);
        at += BroadcastHead.Length;
        frame[at++] = (byte)'"';
        encodedId.CopyTo(frame.AsSpan(at));
        at += encodedId.Length;
        frame[at++] = (byte)'"';
        frame[at++] = (byte)',';
        tail.CopyTo(frame, at);
        return frame;
    }

    private static void WriteCaller(Utf8JsonWriter writer, string name, string callerType, UserId? userId)
    {
        writer.WriteStartObject(name);
        writer.WriteString("type", callerType);
        if (userId is { } user)
        {
            writer.WriteString("user_id", user.ToString());
        }
        else
        {
            writer.WriteNull("user_id");
        }

        writer.WriteEndObject();
    }
}
