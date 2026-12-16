using System.Text.Json;
using System.Text.Json.Serialization;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Realtime;

// The realtime protocol's messages (spec 0042, "Protocol"): JSON text frames, one object per frame, each with a type.
// The server reads client messages by hand (unknown fields are ignored, a wrong field answers message_invalid); these
// records are the shapes contract/realtime.yaml exports, and the server writes its own messages from them.

/// <summary>Signs a connection in, or renews its credential (spec 0042, AC-2 and AC-12).</summary>
/// <param name="Type">Always <c>auth</c>.</param>
/// <param name="Token">An end user access token, a server key (<c>ork_</c>) or an agent token (<c>ora_</c>); left out for a guest.</param>
public sealed record RealtimeAuth(string Type, string? Token);

/// <summary>Subscribes to a channel (spec 0042, AC-3).</summary>
/// <param name="Type">Always <c>subscribe</c>.</param>
/// <param name="Id">The client's ID for the subscription, <c>^[A-Za-z0-9_-]{1,64}$</c>, unique on the connection.</param>
/// <param name="Channel">The channel: <c>db.{database}.{table}</c>, <c>db.{database}.{table}.{row id}</c>, <c>storage.{bucket}</c>, <c>account</c>, <c>presence.{room}</c> or <c>broadcast.{room}</c>.</param>
/// <param name="Filter">On <c>db.{database}.{table}</c> only: 1 to 8 column names and the values they must equal.</param>
public sealed record RealtimeSubscribe(string Type, string Id, string Channel, Dictionary<string, JsonElement>? Filter);

/// <summary>Ends a subscription (spec 0042, AC-3).</summary>
/// <param name="Type">Always <c>unsubscribe</c>.</param>
/// <param name="Id">The subscription's ID.</param>
public sealed record RealtimeUnsubscribe(string Type, string Id);

/// <summary>Asks for a <c>pong</c>.</summary>
/// <param name="Type">Always <c>ping</c>.</param>
public sealed record RealtimePing(string Type);

/// <summary>The answer to a good <c>auth</c> (spec 0042, AC-2).</summary>
/// <param name="Type">Always <c>ready</c>.</param>
/// <param name="Caller">Who the connection acts as.</param>
/// <param name="ExpiresAt">When the credential stops being valid; send a new <c>auth</c> before it. Null for a guest or a credential that never expires.</param>
/// <param name="Limits">The connection's limits.</param>
/// <param name="Cursor">A resume cursor at the place the connection joined the log (spec 0046, AC-1); keep the latest one from <c>ready</c>, <c>event</c>, <c>pong</c> or <c>resumed</c>.</param>
public sealed record RealtimeReady(string Type, RealtimeCallerInfo Caller, DateTimeOffset? ExpiresAt, RealtimeLimits Limits, string Cursor);

/// <summary>Who a connection acts as.</summary>
/// <param name="Type">One of <c>user</c>, <c>guest</c>, <c>api_key</c>, <c>agent</c>.</param>
/// <param name="UserId">The end user, for a user; otherwise null.</param>
public sealed record RealtimeCallerInfo(string Type, UserId? UserId);

/// <summary>A connection's limits (spec 0042, AC-15; spec 0044, AC-3).</summary>
/// <param name="MaxSubscriptions">The most subscriptions one connection may hold.</param>
/// <param name="MaxMessageBytes">The largest frame the server reads.</param>
/// <param name="MaxMessagesPerWindow">The most messages the client may send per window.</param>
/// <param name="WindowSeconds">The window's length in seconds.</param>
/// <param name="MaxPresenceStateBytes">The largest presence state, counted on the text as sent.</param>
/// <param name="MaxBroadcastBytes">The largest broadcast payload, counted on the text as sent.</param>
/// <param name="MaxRoomSendsPerWindow">The most presence and broadcast messages the client may send per window.</param>
public sealed record RealtimeLimits(
    int MaxSubscriptions,
    int MaxMessageBytes,
    int MaxMessagesPerWindow,
    int WindowSeconds,
    int MaxPresenceStateBytes,
    int MaxBroadcastBytes,
    int MaxRoomSendsPerWindow);

/// <summary>The answer to a good <c>subscribe</c>.</summary>
/// <param name="Type">Always <c>subscribed</c>.</param>
/// <param name="Id">The subscription's ID.</param>
/// <param name="Channel">The channel, as sent.</param>
public sealed record RealtimeSubscribed(string Type, string Id, string Channel);

/// <summary>A subscription ended, on request or because its channel went away (spec 0042, AC-13).</summary>
/// <param name="Type">Always <c>unsubscribed</c>.</param>
/// <param name="Id">The subscription's ID.</param>
/// <param name="Reason"><c>requested</c>, <c>realtime.channel_gone</c>, or <c>realtime.channel_forbidden</c> when a room rule or label change took a room away.</param>
public sealed record RealtimeUnsubscribed(string Type, string Id, string Reason);

/// <summary>One event for one or more of the connection's subscriptions (spec 0042, AC-6 and AC-7).</summary>
/// <param name="Type">Always <c>event</c>.</param>
/// <param name="Subscriptions">Every subscription of this connection the event matched.</param>
/// <param name="Event">The event.</param>
/// <param name="Cursor">The place of this event in the log, signed for this connection (spec 0046): keep the latest and send it in <c>resume</c> after a reconnect. Opaque.</param>
public sealed record RealtimeEventMessage(string Type, IReadOnlyList<string> Subscriptions, RealtimeEvent Event, string Cursor);

/// <summary>A delivered event. It carries no actor.</summary>
/// <param name="Id">The event's ID (<c>evt_</c>), the same as in the event log and webhooks.</param>
/// <param name="Type">The event type, such as <c>db.row.created</c>, <c>db.row.left</c> or <c>storage.file.left</c>.</param>
/// <param name="Topic">The topic, such as <c>db.default.messages.created</c>.</param>
/// <param name="OccurredAt">When the change happened.</param>
/// <param name="Data">The event's data: for rows <c>{table, row}</c>, <c>{table, row, changed}</c> or <c>{table, row: {id}}</c>.</param>
/// <param name="Truncated">Present and true when the event was too large and only the row's ID is sent.</param>
public sealed record RealtimeEvent(
    EventId Id,
    string Type,
    string Topic,
    DateTimeOffset OccurredAt,
    JsonElement Data,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Truncated);

/// <summary>A refusal or an ending (spec 0042, "Protocol error codes").</summary>
/// <param name="Type">Always <c>error</c>.</param>
/// <param name="Code">The stable error code.</param>
/// <param name="Message">What went wrong, for a person.</param>
/// <param name="Hint">What to do about it, or null.</param>
/// <param name="Id">The subscription the error is about, or null.</param>
/// <param name="Field">The filter column the error is about, or null.</param>
public sealed record RealtimeError(string Type, string Code, string Message, string? Hint, string? Id, string? Field);

/// <summary>The answer to <c>ping</c>.</summary>
/// <param name="Type">Always <c>pong</c>.</param>
/// <param name="Cursor">The place in the log up to which this connection has been sent every event of its subscriptions (spec 0046). Opaque.</param>
public sealed record RealtimePong(string Type, string Cursor);

/// <summary>Subscribes to several channels at once and replays what the client missed since a cursor (spec 0046, AC-2).</summary>
/// <param name="Type">Always <c>resume</c>.</param>
/// <param name="Cursor">The latest <c>cursor</c> the client got on a <c>ready</c>, <c>event</c>, <c>pong</c> or <c>resumed</c> of its previous connection.</param>
/// <param name="Subscriptions">1 to <c>limits.max_subscriptions</c> subscriptions, as <c>subscribe</c> takes them; no <c>presence.{room}</c> or <c>broadcast.{room}</c>.</param>
public sealed record RealtimeResume(string Type, string Cursor, IReadOnlyList<RealtimeResumeEntry> Subscriptions);

/// <summary>One subscription of a <c>resume</c>.</summary>
/// <param name="Id">The client's ID for the subscription, <c>^[A-Za-z0-9_-]{1,64}$</c>, unique on the connection.</param>
/// <param name="Channel">The channel: <c>db.{database}.{table}</c>, <c>db.{database}.{table}.{row id}</c>, <c>storage.{bucket}</c> or <c>account</c>.</param>
/// <param name="Filter">On <c>db.{database}.{table}</c> only: 1 to 8 column names and the values they must equal.</param>
public sealed record RealtimeResumeEntry(string Id, string Channel, Dictionary<string, JsonElement>? Filter);

/// <summary>The end of a resume's replay (spec 0046, AC-3): after it, only live events.</summary>
/// <param name="Type">Always <c>resumed</c>.</param>
/// <param name="Complete">True when every event the client missed was sent; false when nothing was replayed and the client should fetch again what is on screen.</param>
/// <param name="Reason">Why nothing was replayed: <c>realtime.resume_invalid</c>, <c>realtime.resume_expired</c>, <c>realtime.resume_changed</c> or <c>realtime.resume_unavailable</c>; null when complete.</param>
/// <param name="Replayed">How many event frames the replay sent.</param>
/// <param name="Cursor">A resume cursor at the place the replay read up to; after <c>complete: false</c>, keep it once the fetch is done.</param>
public sealed record RealtimeResumed(string Type, bool Complete, string? Reason, int Replayed, string Cursor);

/// <summary>Tracks, updates or untracks the connection in a room's presence (spec 0044, AC-3).</summary>
/// <param name="Type">Always <c>presence</c>.</param>
/// <param name="Id">A <c>presence.{room}</c> subscription of this connection.</param>
/// <param name="State">A JSON object of at most <c>limits.max_presence_state_bytes</c>: the first one joins, later ones update. Null or left out leaves the room.</param>
public sealed record RealtimePresence(string Type, string Id, JsonElement? State);

/// <summary>Sends a message to everyone else subscribed to a room's broadcast channel (spec 0044, AC-5). Never stored.</summary>
/// <param name="Type">Always <c>broadcast</c>.</param>
/// <param name="Id">A <c>broadcast.{room}</c> subscription of this connection.</param>
/// <param name="Event">The app's name for the message, <c>^[A-Za-z0-9_.:-]{1,64}$</c>, such as <c>cursor</c>.</param>
/// <param name="Payload">Any JSON value of at most <c>limits.max_broadcast_bytes</c>, relayed as sent; left out is null.</param>
public sealed record RealtimeBroadcast(string Type, string Id, string Event, JsonElement? Payload);

/// <summary>A change to a room's presence, for one <c>presence.{room}</c> subscription (spec 0044, AC-3 and AC-4).</summary>
/// <param name="Type">Always <c>presence</c>.</param>
/// <param name="Id">The subscription.</param>
/// <param name="Room">The room.</param>
/// <param name="Event"><c>sync</c> (every member, right after subscribed), <c>join</c>, <c>update</c> or <c>leave</c> (one member each).</param>
/// <param name="Members">The members: all of them for sync, the one that changed otherwise; leave carries its last state.</param>
public sealed record RealtimePresenceMessage(string Type, string Id, string Room, string Event, IReadOnlyList<RealtimePresenceMember> Members);

/// <summary>One connection in a room's presence (spec 0044, AC-3).</summary>
/// <param name="Key">An opaque key, new on each join and stable through updates.</param>
/// <param name="Caller">Who the member is, from its credential, never from its state.</param>
/// <param name="State">The member's state, as it sent it.</param>
/// <param name="Self">Present and true only on a frame to the member's own connection.</param>
public sealed record RealtimePresenceMember(
    string Key,
    RealtimeCallerInfo Caller,
    JsonElement State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Self);

/// <summary>A message broadcast to a room, for one <c>broadcast.{room}</c> subscription (spec 0044, AC-5).</summary>
/// <param name="Type">Always <c>broadcast</c>.</param>
/// <param name="Id">The recipient's subscription.</param>
/// <param name="Room">The room.</param>
/// <param name="Event">The sender's event name.</param>
/// <param name="Payload">The payload as the sender sent it.</param>
/// <param name="From">Who sent it.</param>
public sealed record RealtimeBroadcastMessage(string Type, string Id, string Room, string Event, JsonElement Payload, RealtimeCallerInfo From);
