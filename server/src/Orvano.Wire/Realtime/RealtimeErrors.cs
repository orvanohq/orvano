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
        "The message is not a JSON object, names an unknown or reserved type, or has a field of the wrong kind. The connection stays open.",
        "Send one JSON object per text frame with a type of auth, subscribe, unsubscribe or ping.",
        Docs);

    /// <summary>A channel name that breaks the grammar or names no known kind.</summary>
    public static readonly ErrorDefinition ChannelInvalid = new("realtime.channel_invalid", 400, "Channel name not valid",
        "The channel breaks the grammar or names no known kind. Channels are db.{table}, db.{table}.{row id}, storage.{bucket} and account.",
        "Check the table or bucket name and that a row ID is a lowercase UUID.",
        Docs);

    /// <summary>A channel kind reserved for a later feature.</summary>
    public static readonly ErrorDefinition ChannelUnsupported = new("realtime.channel_unsupported", 400, "Channel not available yet",
        "presence.{room} and broadcast.{room} are reserved for a later version of Orvano.",
        "Use db.{table}, db.{table}.{row id}, storage.{bucket} or account for now.",
        Docs);

    /// <summary>A table or bucket that does not exist, or that the caller can never read.</summary>
    public static readonly ErrorDefinition ChannelNotFound = new("realtime.channel_not_found", 404, "Channel not found",
        "The project has no such table or bucket, or its read rules let no caller like you read it. Both answer the same.",
        "Check the name, and the table's read rule: a table whose read rule is empty is open only to server keys.",
        Docs);

    /// <summary>A channel the caller may not use: <c>account</c> for a non user, or a key or agent without the channel's scope.</summary>
    public static readonly ErrorDefinition ChannelForbidden = new("realtime.channel_forbidden", 403, "Channel not allowed",
        "The account channel is only for an end user, and a server key or agent token needs database.read for db channels and storage.read for storage channels.",
        "Sign in as an end user for account, or use a key or agent token that holds the scope the hint names.",
        Docs);

    /// <summary>A filter that is not an object of 1 to 8 allowed columns with values of their type.</summary>
    public static readonly ErrorDefinition FilterInvalid = new("realtime.filter_invalid", 400, "Filter not valid",
        "A filter is an object of 1 to 8 column names and values, on db.{table} only. The column must be text, enum, integer, boolean, relation, file, id or owner_id, and the value of its type.",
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
        "Reconnect, then fetch again what is on screen; events sent while you were away are not replayed.",
        Docs);

    /// <summary>The client sent more messages than the window allows.</summary>
    public static readonly ErrorDefinition RateLimited = new("realtime.rate_limited", 429, "Too many messages",
        "The client sent more messages than Realtime:MaxMessagesPerWindow allows in 10 seconds.",
        "Reconnect after a short wait and send fewer messages.",
        Docs);

    /// <summary>The server restarted its event stream.</summary>
    public static readonly ErrorDefinition Restarting = new("realtime.restarting", 503, "Stream restarted",
        "The server restarted its event stream (the event log moved on without it, or could not be read for a while), so it closed this connection.",
        "Reconnect, then fetch again what is on screen.",
        Docs);

    /// <summary>A subscribed table or bucket went away, or became closed to the caller; sent as an <c>unsubscribed</c> reason.</summary>
    public static readonly ErrorDefinition ChannelGone = new("realtime.channel_gone", 404, "Channel gone",
        "The table or bucket of this subscription was dropped or renamed, or its rules no longer let you read it. Sent as the reason of an unsubscribed message.",
        "Subscribe again to the new name, or stop showing it.",
        Docs);

    /// <summary>Every realtime code, in the order the protocol lists them.</summary>
    public static IReadOnlyList<ErrorDefinition> All { get; } =
    [
        UpgradeRequired, ProtocolUnsupported, ConnectionLimit, AuthRequired, MessageInvalid, ChannelInvalid, ChannelUnsupported,
        ChannelNotFound, ChannelForbidden, FilterInvalid, SubscriptionExists, SubscriptionNotFound, SubscriptionLimit, IdentityChanged,
        SessionEnded, CredentialRevoked, TokenExpired, ProjectGone, TooSlow, RateLimited, Restarting, ChannelGone,
    ];
}
