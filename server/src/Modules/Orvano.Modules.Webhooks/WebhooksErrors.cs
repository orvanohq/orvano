using Orvano.Wire.Errors;

namespace Orvano.Modules.Webhooks;

/// <summary>The webhook endpoints' own codes (spec 0057, "Error codes"; spec 0058 adds the delivery log's).</summary>
internal static class WebhooksErrors
{
    private const string Docs = "/docs/webhooks/";

    public static readonly ErrorDefinition NotFound = new("webhook.not_found", 404, "No such webhook",
        "The project has no webhook with this ID.",
        "List the project's webhooks.",
        Docs);

    public static readonly ErrorDefinition LimitReached = new("webhook.limit_reached", 409, "Too many webhooks",
        "The project already holds the most webhooks allowed (Webhooks:MaxPerProject).",
        "Delete one you no longer use, or ask the operator to raise Webhooks:MaxPerProject.",
        Docs);

    public static readonly ErrorDefinition UrlInvalid = new("webhook.url_invalid", 422, "That URL cannot take webhooks",
        "A webhook URL is an absolute https URL of at most 2,048 characters with a full host name or a public IP address, and no user name, password or fragment.",
        "Use an absolute https:// URL with a public host name and no user name, password or fragment.",
        Docs);

    public static readonly ErrorDefinition UrlNotAllowed = new("webhook.url_not_allowed", 422, "That address is not allowed",
        "Webhooks reach only public addresses: never private, loopback, link local, metadata or reserved ones, nor the server's own.",
        "Point the webhook at a public address. An operator can allow a private range with Webhooks:AllowPrivateRanges.",
        Docs);

    public static readonly ErrorDefinition EventPatternInvalid = new("webhook.event_pattern_invalid", 422, "That event pattern matches nothing",
        "An event pattern is *, or 2 or 3 dot separated parts of lowercase letters, digits, _ and - or *, that matches a deliverable event type or topic. A webhook holds 1 to 50 patterns, none twice.",
        "Use a type or topic such as db.default.posts.* or user.created; list the types with GET /v1/webhooks/event_types.",
        Docs);

    public static readonly ErrorDefinition MessageNotFound = new("webhook_message.not_found", 404, "No such webhook message",
        "The webhook has no message with this ID. Messages leave the log once they have been final longer than Webhooks:Messages:Retention.",
        "List the webhook's messages; messages older than the retention are gone.",
        Docs);

    public static readonly ErrorDefinition MessageNotFinal = new("webhook_message.not_final", 409, "That message is still being delivered",
        "Only a message that succeeded, failed or was canceled can be replayed.",
        "Wait until it succeeds or fails, then replay it.",
        Docs);

    public static readonly ErrorDefinition AttemptLimit = new("webhook_message.attempt_limit", 409, "That message has been tried too often",
        "A message keeps at most 20 tries: up to 8 automatic ones and the rest replays.",
        "A message keeps at most 20 tries; send a test event to check the receiver.",
        Docs);

    public static readonly ErrorDefinition Disabled = new("webhook.disabled", 409, "That webhook is turned off",
        "A webhook that is off sends nothing but test events, so a replay or a recover would wait for ever.",
        "Turn it on first; a test event works while it is off.",
        Docs);

    public static readonly ErrorDefinition Backlog = new("webhook.backlog", 409, "That webhook has too many messages waiting",
        "The webhook already holds the most open messages allowed (Webhooks:MaxPendingPerEndpoint).",
        "Wait for the waiting messages to finish, or raise Webhooks:MaxPendingPerEndpoint.",
        Docs);

    public static readonly ErrorDefinition TestLimitReached = new("webhook.test_limit_reached", 429, "Too many test events",
        "A webhook takes at most 10 test events in any hour. Retry-After says when the next one fits.",
        "A webhook takes 10 test events an hour; try again later.",
        Docs);

    public static IReadOnlyList<ErrorDefinition> All { get; } =
        [NotFound, LimitReached, UrlInvalid, UrlNotAllowed, EventPatternInvalid, MessageNotFound, MessageNotFinal, AttemptLimit, Disabled, Backlog, TestLimitReached];
}
