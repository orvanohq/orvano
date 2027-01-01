namespace Orvano.Wire.Realtime;

/// <summary>
/// The realtime protocol's fixed facts (spec 0042, "Protocol"): the subprotocol, the message types, the channels, the
/// filter types and the close codes. The server reads them, and <c>contract/realtime.yaml</c> is written from them.
/// </summary>
public static class RealtimeProtocol
{
    /// <summary>The one WebSocket subprotocol the server accepts.</summary>
    public const string Subprotocol = "orvano.v1";

    /// <summary>The operation that opens a connection.</summary>
    public const string ConnectOperation = "realtime.connect";

    /// <summary>The length in seconds of the inbound message window.</summary>
    public const int WindowSeconds = 10;

    /// <summary>The <c>unsubscribed</c> reason for a client's own request.</summary>
    public const string ReasonRequested = "requested";

    /// <summary>The messages a client sends, by type.</summary>
    public static IReadOnlyList<RealtimeMessageInfo> ClientMessages { get; } =
    [
        new("auth", typeof(RealtimeAuth), "Signs the connection in, first; later renews the credential before expires_at."),
        new("subscribe", typeof(RealtimeSubscribe), "Subscribes to a channel; answered by subscribed or an error with the same id."),
        new("unsubscribe", typeof(RealtimeUnsubscribe), "Ends a subscription; answered by unsubscribed."),
        new("ping", typeof(RealtimePing), "Answered by pong."),
        new("presence", typeof(RealtimePresence), "Tracks the connection in a room's presence with a state, updates it, or (state null) leaves; answered only by the room's presence messages, or an error with the same id."),
        new("broadcast", typeof(RealtimeBroadcast), "Sends an event to everyone else subscribed to the room's broadcast channel; never stored, never echoed; answered only by an error with the same id."),
        new("resume", typeof(RealtimeResume), "Once, before any subscribe: subscribes to every listed channel and replays, in log order, the events they missed since the cursor; answered by subscribed or an error per entry, the replayed events, then resumed."),
    ];

    /// <summary>The messages the server sends, by type.</summary>
    public static IReadOnlyList<RealtimeMessageInfo> ServerMessages { get; } =
    [
        new("ready", typeof(RealtimeReady), "The answer to a good auth."),
        new("subscribed", typeof(RealtimeSubscribed), "The answer to a good subscribe."),
        new("unsubscribed", typeof(RealtimeUnsubscribed), "A subscription ended, on request or because its channel went away."),
        new("event", typeof(RealtimeEventMessage), "One event for every matching subscription of the connection, in log order."),
        new("error", typeof(RealtimeError), "A refusal; for an ending it comes right before the close."),
        new("pong", typeof(RealtimePong), "The answer to ping."),
        new("presence", typeof(RealtimePresenceMessage), "A room's presence for one presence subscription: sync right after subscribed, then join, update and leave in one order for every subscriber."),
        new("broadcast", typeof(RealtimeBroadcastMessage), "A message another connection broadcast to the room, for one broadcast subscription."),
        new("resumed", typeof(RealtimeResumed), "The end of a resume's replay: complete, or not (then nothing was replayed and the client fetches again). Live events follow."),
    ];

    /// <summary>Message types kept for later features; a client sending one gets <c>realtime.message_invalid</c>. None since spec 0046.</summary>
    public static IReadOnlyList<string> ReservedMessages { get; } = [];

    /// <summary>
    /// A room (spec 0044, AC-1): 1 to 8 segments of letters, digits, <c>_</c> and <c>-</c> (each at most 64) joined by
    /// dots, at most <see cref="MaxRoomLength"/> characters, compared case sensitively.
    /// </summary>
    public const string RoomGrammar = "^[A-Za-z0-9_-]{1,64}(\\.[A-Za-z0-9_-]{1,64}){0,7}$";

    /// <summary>The longest room name.</summary>
    public const int MaxRoomLength = 128;

    /// <summary>The channels.</summary>
    public static IReadOnlyList<RealtimeChannelInfo> Channels { get; } =
    [
        new("db.{database}.{table}", "^db\\.[a-z][a-z0-9_]{0,31}\\.[a-z][a-z0-9_]{0,62}$", "Row events of one table of one database (spec 0094: default for the project's own). Anyone; a server key or agent token also needs database.read. Takes an optional filter.", true),
        new("db.{database}.{table}.{row_id}", "^db\\.[a-z][a-z0-9_]{0,31}\\.[a-z][a-z0-9_]{0,62}\\.[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", "Row events of one row, its ID a lowercase UUID. The same rules as db.{database}.{table}; no filter.", false),
        new("storage.{bucket}", "^storage\\.[a-z0-9][a-z0-9_-]{0,62}$", "File events of one bucket. A server key or agent token also needs storage.read; no filter.", false),
        new("account", "^account$", "The signed in end user's own account and session events; end users only; no filter.", false),
        new("presence.{room}", "^presence\\.[A-Za-z0-9_-]{1,64}(\\.[A-Za-z0-9_-]{1,64}){0,7}$", "Who is in a room, each with a small state. The room's join rule decides who may subscribe (signed in users when no rule matches); tracking also needs its send rule, and realtime.write for a key or agent. The room is at most 128 characters; no filter.", false),
        new("broadcast.{room}", "^broadcast\\.[A-Za-z0-9_-]{1,64}(\\.[A-Za-z0-9_-]{1,64}){0,7}$", "Messages to everyone else in a room, never stored. The room's join rule decides who may subscribe; sending also needs its send rule, and realtime.write for a key or agent. The room is at most 128 characters; no filter.", false),
    ];

    /// <summary>The column types a filter may name, and the JSON kind of the value.</summary>
    public static IReadOnlyList<RealtimeFilterType> FilterTypes { get; } =
    [
        new("text", "string", "Compared exactly."),
        new("enum", "string", "One of the column's values."),
        new("integer", "integer", "A JSON integer within 64 bits, no fraction or exponent."),
        new("boolean", "boolean", "true or false."),
        new("relation", "uuid", "A UUID string."),
        new("file", "uuid", "A UUID string."),
        new("id", "uuid", "A UUID string; the row's own ID."),
        new("owner_id", "user_id", "A usr_ ID."),
    ];

    /// <summary>The close codes the server uses.</summary>
    public static IReadOnlyList<RealtimeCloseInfo> CloseCodes { get; } =
    [
        new(RealtimeCloseCodes.Stopping, "Server stopping.", "Reconnect with backoff."),
        new(RealtimeCloseCodes.BinaryFrame, "A binary frame was sent.", "Send JSON text frames only."),
        new(RealtimeCloseCodes.TooBig, "A frame was larger than limits.max_message_bytes.", "Send smaller messages."),
        new(RealtimeCloseCodes.Credential, "The credential was refused, expired or revoked, or its session ended.", "Sign in or refresh, then reconnect."),
        new(RealtimeCloseCodes.IdentityChanged, "A renew named another caller.", "Reconnect with the new credential."),
        new(RealtimeCloseCodes.ProjectGone, "The project was deleted.", "Stop."),
        new(RealtimeCloseCodes.TooSlow, "The client read too slowly.", "Reconnect, then resume with your last cursor; fetch again what is on screen only when the resume is refused."),
        new(RealtimeCloseCodes.Restarting, "The server restarted its event stream.", "Reconnect, then resume with your last cursor; fetch again what is on screen only when the resume is refused."),
        new(RealtimeCloseCodes.Limited, "A rate or connection limit.", "Reconnect after a backoff."),
    ];
}

/// <summary>The WebSocket close codes of spec 0042.</summary>
public static class RealtimeCloseCodes
{
    /// <summary>The server is stopping.</summary>
    public const int Stopping = 1001;

    /// <summary>A binary frame arrived.</summary>
    public const int BinaryFrame = 1003;

    /// <summary>A frame was too big.</summary>
    public const int TooBig = 1009;

    /// <summary>The credential was refused, expired or revoked, or its session ended.</summary>
    public const int Credential = 4001;

    /// <summary>A renew named another caller.</summary>
    public const int IdentityChanged = 4003;

    /// <summary>The project was deleted.</summary>
    public const int ProjectGone = 4004;

    /// <summary>The client read too slowly.</summary>
    public const int TooSlow = 4008;

    /// <summary>The server restarted its event stream.</summary>
    public const int Restarting = 4011;

    /// <summary>A rate or connection limit.</summary>
    public const int Limited = 4029;
}

/// <summary>One message type of the protocol.</summary>
/// <param name="Type">The value of the message's <c>type</c> field.</param>
/// <param name="Shape">The record whose JSON Schema describes it.</param>
/// <param name="Description">What it does.</param>
public sealed record RealtimeMessageInfo(string Type, Type Shape, string Description);

/// <summary>One channel kind.</summary>
/// <param name="Pattern">The channel as written in the docs.</param>
/// <param name="Grammar">The regular expression a channel of this kind matches.</param>
/// <param name="Description">Who may subscribe and what it delivers.</param>
/// <param name="Filter">Whether it takes a filter.</param>
public sealed record RealtimeChannelInfo(string Pattern, string Grammar, string Description, bool Filter);

/// <summary>One column type a filter may name.</summary>
/// <param name="Column">The column type.</param>
/// <param name="Value">The JSON value it takes: <c>string</c>, <c>integer</c>, <c>boolean</c>, <c>uuid</c> or <c>user_id</c>.</param>
/// <param name="Description">How it compares.</param>
public sealed record RealtimeFilterType(string Column, string Value, string Description);

/// <summary>One close code.</summary>
/// <param name="Code">The WebSocket close code.</param>
/// <param name="Meaning">Why the server closes with it.</param>
/// <param name="ClientShould">What a client should do.</param>
public sealed record RealtimeCloseInfo(int Code, string Meaning, string ClientShould);
