using Orvano.Wire.Errors;

namespace Orvano.Wire.Realtime;

/// <summary>
/// The realtime error codes (spec 0042, "Protocol error codes"). Three answer the upgrade request as problems; the rest
/// travel in <c>error</c> messages on the socket, each with the HTTP status the nearest REST answer would have, so
/// <c>errors.yaml</c> lists them beside every other code.
/// </summary>
public static class RealtimeErrors
{
    private const string Docs = "/docs/realtime/";

    /// <summary>The request to <c>/v1/realtime</c> was not a WebSocket upgrade.</summary>
    public static readonly ErrorDefinition UpgradeRequired = new("realtime.upgrade_required", 426, "WebSocket upgrade required",
        "GET /v1/realtime only answers a WebSocket upgrade request.",
        "Open the URL with a WebSocket client and the subprotocol orvano.v1.",
        Docs);

    /// <summary>The upgrade did not offer the <c>orvano.v1</c> subprotocol.</summary>
    public static readonly ErrorDefinition ProtocolUnsupported = new("realtime.protocol_unsupported", 400, "Subprotocol not offered",
        "The WebSocket upgrade must offer the subprotocol orvano.v1, the only protocol this server speaks.",
        "Pass \"orvano.v1\" as the protocol when you open the socket, for example new WebSocket(url, \"orvano.v1\").",
        Docs);

    /// <summary>The instance, the address, the credential or the project already holds the most connections allowed.</summary>
    public static readonly ErrorDefinition ConnectionLimit = new("realtime.connection_limit", 429, "Too many realtime connections",
        "The instance, your address, your credential or the project already holds the most realtime connections allowed.",
        "Close connections you no longer use, share one connection per client, and try again after Retry-After.",
        Docs);

    /// <summary>The first message was not <c>auth</c>, or no <c>auth</c> came in time.</summary>
    public static readonly ErrorDefinition AuthRequired = new("realtime.auth_required", 401, "Send auth first",
        "The first message on a realtime connection must be auth, sent within Realtime:AuthTimeout (10 seconds by default).",
        "Send {\"type\":\"auth\"} for a guest, or {\"type\":\"auth\",\"token\":\"...\"} with an access token, a server key or an agent token, right after the socket opens.",
        Docs);

    /// <summary>A message that is not a JSON object with a known <c>type</c> and fields of the right kind.</summary>
    public static readonly ErrorDefinition MessageInvalid = new("realtime.message_invalid", 400, "Message not understood",
        "The message is not a JSON object, names an unknown or reserved type, or has a field of the wrong kind. The field says which one, when there is one. The connection stays open.",
        "Send one JSON object per text frame with a type of auth, subscribe, unsubscribe, ping, presence or broadcast.",
        Docs);

    /// <summary>A channel name that breaks the grammar or names no known kind.</summary>
    public static readonly ErrorDefinition ChannelInvalid = new("realtime.channel_invalid", 400, "Channel name not valid",
        "The channel breaks the grammar or names no known kind. Channels are db.{database}.{table}, db.{database}.{table}.{row id}, storage.{bucket}, account, presence.{room} and broadcast.{room}.",
        "Check the database, table or bucket name, that a row ID is a lowercase UUID, and that a room is 1 to 8 segments of letters, digits, _ and - joined by dots, 128 characters at most. A db channel names its database first, such as db.default.posts.",
        Docs);

    /// <summary>A table or bucket that does not exist, or that the caller can never read.</summary>
    public static readonly ErrorDefinition ChannelNotFound = new("realtime.channel_not_found", 404, "Channel not found",
        "The project has no such database, table or bucket, or its read rules let no caller like you read it. All answer the same.",
        "Check the name, and the table's read rule: one that can never match you answers like a table that does not exist.",
        Docs);

    /// <summary>A channel the caller may not use: <c>account</c> for a non user, a key or agent without the channel's scope, or a room its rules refuse.</summary>
    public static readonly ErrorDefinition ChannelForbidden = new("realtime.channel_forbidden", 403, "Channel not allowed",
        "The account channel is only for an end user, a server key or agent token needs database.read for db channels and storage.read for storage channels, and a presence or broadcast room takes only the callers its room rules let join (signed in users when no rule matches). Also sent as the reason of an unsubscribed message when a room rule or label change takes the room away.",
        "Sign in as an end user for account, use a key or agent token that holds the scope the hint names, or ask the project's developers to change the room rules.",
        Docs);

    /// <summary>A filter that is not an object of 1 to 8 allowed columns with values of their type.</summary>
    public static readonly ErrorDefinition FilterInvalid = new("realtime.filter_invalid", 400, "Filter not valid",
        "A filter is an object of 1 to 8 column names and values, on db.{database}.{table} only. The column must be text, enum, integer, boolean, relation, file, id or owner_id, and the value of its type.",
        "Fix the column the field names. decimal, datetime, json, created_at and updated_at cannot be filtered on.",
        Docs);

    /// <summary>A subscription ID already used on this connection.</summary>
    public static readonly ErrorDefinition SubscriptionExists = new("realtime.subscription_exists", 409, "Subscription ID in use",
        "This connection already has a subscription with that id.",
        "Pick another id, or unsubscribe the old one first.",
        Docs);

    /// <summary>An unsubscribe for an ID this connection does not hold.</summary>
    public static readonly ErrorDefinition SubscriptionNotFound = new("realtime.subscription_not_found", 404, "Subscription not found",
        "This connection has no subscription with that id.",
        "Use the id you sent in subscribe.",
        Docs);

    /// <summary>The connection already holds the most subscriptions allowed.</summary>
    public static readonly ErrorDefinition SubscriptionLimit = new("realtime.subscription_limit", 409, "Too many subscriptions",
        "This connection already holds the most subscriptions allowed (Realtime:MaxSubscriptions, 100 by default).",
        "Unsubscribe channels you no longer show, or use a table channel with a filter instead of many row channels.",
        Docs);

    /// <summary>A renew with a credential for another caller.</summary>
    public static readonly ErrorDefinition IdentityChanged = new("realtime.identity_changed", 403, "Different caller",
        "A new auth on an open connection must be for the same caller: the same user, the same key or the same agent token.",
        "Open a new connection to act as another caller.",
        Docs);

    /// <summary>The connection's session ended, or its user was blocked or deleted.</summary>
    public static readonly ErrorDefinition SessionEnded = new("realtime.session_ended", 401, "Session ended",
        "The session behind this connection ended: the user signed out, was signed out, was blocked or was deleted.",
        "Sign the user in again, then open a new connection.",
        Docs);

    /// <summary>The connection's key, agent token or signing key was revoked.</summary>
    public static readonly ErrorDefinition CredentialRevoked = new("realtime.credential_revoked", 401, "Credential revoked",
        "The key, agent token or signing key behind this connection was revoked.",
        "Get a new credential, then open a new connection.",
        Docs);

    /// <summary>The credential's time ran out before a new <c>auth</c> arrived.</summary>
    public static readonly ErrorDefinition TokenExpired = new("realtime.token_expired", 401, "Credential expired",
        "The credential behind this connection expired before a new auth message renewed it.",
        "Refresh the access token and send it in a new auth message before ready's expires_at.",
        Docs);

    /// <summary>The connection's project was deleted.</summary>
    public static readonly ErrorDefinition ProjectGone = new("realtime.project_gone", 404, "Project deleted",
        "The project this connection belongs to was deleted.",
        "Stop reconnecting to this project.",
        Docs);

    /// <summary>The connection's send queue filled up.</summary>
    public static readonly ErrorDefinition TooSlow = new("realtime.too_slow", 429, "Client too slow",
        "The client did not read events as fast as they came, so its send queue filled and the server closed the connection.",
        "Reconnect, then resume with your last cursor; fetch again what is on screen only when the resume is refused.",
        Docs);

    /// <summary>The client sent more messages than the window allows.</summary>
    public static readonly ErrorDefinition RateLimited = new("realtime.rate_limited", 429, "Too many messages",
        "The client sent more messages than Realtime:MaxMessagesPerWindow allows in 10 seconds.",
        "Reconnect after a short wait and send fewer messages.",
        Docs);

    /// <summary>The server restarted its event stream.</summary>
    public static readonly ErrorDefinition Restarting = new("realtime.restarting", 503, "Stream restarted",
        "The server restarted its event stream (the event log moved on without it, or could not be read for a while), so it closed this connection.",
        "Reconnect, then resume with your last cursor; fetch again what is on screen only when the resume is refused.",
        Docs);

    /// <summary>A subscribed table or bucket went away, or became closed to the caller; sent as an <c>unsubscribed</c> reason.</summary>
    public static readonly ErrorDefinition ChannelGone = new("realtime.channel_gone", 404, "Channel gone",
        "The table or bucket of this subscription was dropped or renamed, or its rules no longer let you read it. Sent as the reason of an unsubscribed message.",
        "Subscribe again to the new name, or stop showing it.",
        Docs);

    /// <summary>Tracking presence or broadcasting without the room's <c>send</c> right, or a key or agent without <c>realtime.write</c> (spec 0044).</summary>
    public static readonly ErrorDefinition SendForbidden = new("realtime.send_forbidden", 403, "Sending not allowed",
        "The room's rules do not let this caller track presence or broadcast in it (signed in users only when no rule matches), or a server key or agent token does not hold realtime.write. Also sent when a rule or label change takes the right away from a tracked member, which then leaves the room.",
        "Sign in as a user the room's send rule names, or use a key or agent token that holds realtime.write.",
        Docs + "presence-broadcast/");

    /// <summary>A presence state or broadcast payload over its limit (spec 0044).</summary>
    public static readonly ErrorDefinition PayloadTooLarge = new("realtime.payload_too_large", 413, "Payload too large",
        "A presence state is larger than limits.max_presence_state_bytes (1 KiB by default), or a broadcast payload larger than limits.max_broadcast_bytes (8 KiB by default), counted on the text as sent. The message was dropped; the connection stays open.",
        "Send a smaller state or payload: an ID the others can look up, not the whole record.",
        Docs + "presence-broadcast/");

    /// <summary>Too many presence and broadcast messages on one connection, or too many frames in one project (spec 0044).</summary>
    public static readonly ErrorDefinition RoomRateLimited = new("realtime.room_rate_limited", 429, "Too many room messages",
        "This connection sent more presence and broadcast messages than limits.max_room_sends_per_window in 10 seconds, or the project's rooms on this server queued more frames in the last second than Realtime:MaxRoomFramesPerSecond allows. The message was dropped; the connection stays open.",
        "Send less often: throttle cursor moves and typing signals to a few per second.",
        Docs + "presence-broadcast/");

    /// <summary>A room channel holds the most subscribers, or a room the most presence members (spec 0044).</summary>
    public static readonly ErrorDefinition RoomFull = new("realtime.room_full", 409, "Room full",
        "This room channel already holds the most subscriptions allowed on this server (Realtime:MaxRoomSubscribers, 500 by default), or its presence already holds the most members (Realtime:MaxPresenceMembers, 100 by default).",
        "Split the room into smaller rooms, or try again when someone leaves.",
        Docs + "presence-broadcast/");

    /// <summary>A resume's cursor does not verify for this connection (spec 0046, AC-6 and AC-8).</summary>
    public static readonly ErrorDefinition ResumeInvalid = new("realtime.resume_invalid", 400, "Cursor not valid here",
        "The resume cursor was not issued to this project and this credential (another project, another user or session, another key or agent token), was changed, names a place ahead of the event log, or was signed before the server's master key changed. Nothing was replayed; the subscriptions are live.",
        "Fetch again what is on screen. Keep the latest cursor from event and pong frames of this connection for the next resume.",
        Docs + "resume/");

    /// <summary>A resume's gap is too old or too large to replay (spec 0046, AC-8).</summary>
    public static readonly ErrorDefinition ResumeExpired = new("realtime.resume_expired", 410, "Gap too long to replay",
        "The cursor is older than the resume window (Realtime:ResumeWindow, 2 minutes by default), the event log no longer holds its place, or replaying it would read or send more than the resume limits allow. Nothing was replayed; the subscriptions are live.",
        "Fetch again what is on screen. Ping every 20 to 25 seconds so the cursor you hold stays fresh.",
        Docs + "resume/");

    /// <summary>A change the replay cannot cross happened during a resume's gap (spec 0046, AC-7).</summary>
    public static readonly ErrorDefinition ResumeChanged = new("realtime.resume_changed", 409, "Changed while away",
        "While the client was away, or while the server replayed, the project's table or bucket rules changed, the user's own record changed (labels, a block), or something ended this caller's credential (a signing key revoked). A replay never crosses such a change. Nothing was replayed; the subscriptions are live.",
        "Fetch again what is on screen.",
        Docs + "resume/");

    /// <summary>The server could not replay right now (spec 0046, AC-8).</summary>
    public static readonly ErrorDefinition ResumeUnavailable = new("realtime.resume_unavailable", 503, "Replay unavailable",
        "The server is running as many replays as it allows (Realtime:MaxConcurrentResumes), could not read its event log, or the replay took longer than Realtime:ResumeTimeout. Nothing was replayed; the subscriptions are live.",
        "Fetch again what is on screen.",
        Docs + "resume/");

    /// <summary>Every realtime code, in the order the protocol lists them.</summary>
    public static IReadOnlyList<ErrorDefinition> All { get; } =
    [
        UpgradeRequired, ProtocolUnsupported, ConnectionLimit, AuthRequired, MessageInvalid, ChannelInvalid,
        ChannelNotFound, ChannelForbidden, FilterInvalid, SubscriptionExists, SubscriptionNotFound, SubscriptionLimit, IdentityChanged,
        SessionEnded, CredentialRevoked, TokenExpired, ProjectGone, TooSlow, RateLimited, Restarting, ChannelGone, SendForbidden, PayloadTooLarge,
        RoomRateLimited, RoomFull, ResumeInvalid, ResumeExpired, ResumeChanged, ResumeUnavailable,
    ];
}
