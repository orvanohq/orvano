using Orvano.Wire.Errors;

namespace Orvano.Modules.Webhooks;

/// <summary>The webhook endpoints' own codes (spec 0057, "Error codes").</summary>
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
        "Use a type or topic such as db.posts.* or user.created; list the types with GET /v1/webhooks/event_types.",
        Docs);

    public static IReadOnlyList<ErrorDefinition> All { get; } = [NotFound, LimitReached, UrlInvalid, UrlNotAllowed, EventPatternInvalid];
}
