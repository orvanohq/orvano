using System.ComponentModel.DataAnnotations;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Webhooks.Endpoints;

/// <summary>A webhook endpoint to create in the project in <c>Orvano-Project</c>.</summary>
internal sealed class CreateWebhookRequest
{
    /// <summary>Where to post: an absolute https URL of at most 2,048 characters with a public host, no user name, password or fragment.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Url { get; init; }

    /// <summary>1 to 50 event patterns: <c>*</c>, a type such as <c>user.created</c>, or a topic such as <c>db.default.posts.*</c>. A <c>*</c> part matches exactly one part.</summary>
    [Required]
    public required IReadOnlyList<string?> Events { get; init; }

    /// <summary>A note for people, at most 200 characters.</summary>
    public string? Description { get; init; }

    /// <summary>Whether it receives events. Left out: <see langword="true"/>.</summary>
    public bool? Enabled { get; init; }
}

/// <summary>A change to a webhook endpoint. A field left out stays.</summary>
internal sealed class UpdateWebhookRequest
{
    /// <summary>A new URL, under the same rules as on create.</summary>
    public Optional<string?> Url { get; init; }

    /// <summary>A new list of 1 to 50 event patterns, replacing the old list.</summary>
    public Optional<IReadOnlyList<string?>?> Events { get; init; }

    /// <summary>A new note, at most 200 characters; null or empty clears it.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>
    /// Turns it on or off. While off, events make no messages and open ones are canceled; turning it on (or changing
    /// its URL) starts its health afresh.
    /// </summary>
    public Optional<bool?> Enabled { get; init; }
}

/// <summary>How to rotate a webhook's signing secret.</summary>
internal sealed class RotateWebhookSecretRequest
{
    /// <summary>
    /// How long the old secret keeps signing beside the new one, in seconds: 0 to <c>Webhooks:MaxRotationGrace</c>
    /// (7 days unless changed). Left out, <c>Webhooks:RotationGrace</c> (24 hours unless changed). <c>0</c> stops it at once.
    /// </summary>
    [Range(0, 604800)]
    public int? GraceSeconds { get; init; }
}

/// <summary>The newest message of a webhook.</summary>
/// <param name="Id">The message; starts with <c>msg_</c>. It is the <c>webhook-id</c> header the receiver saw.</param>
/// <param name="EventType">The event's type, such as <c>db.row.created</c>.</param>
/// <param name="Status"><c>pending</c>, <c>retrying</c>, <c>succeeded</c>, <c>failed</c> or <c>canceled</c>.</param>
/// <param name="ResponseStatus">The receiver's status code on the latest try, when it answered.</param>
/// <param name="Error">Why the latest try failed or the message was canceled: <c>address_not_allowed</c>, <c>dns_failed</c>, <c>connect_failed</c>, <c>tls_failed</c>, <c>timeout</c>, <c>redirect</c>, <c>http_status</c>, <c>secret_unavailable</c>, <c>endpoint_disabled</c>, <c>backlog</c> or <c>internal</c>; null otherwise.</param>
/// <param name="CreatedAt">When the event made it.</param>
/// <param name="CompletedAt">When it reached its final state, or null while open.</param>
/// <param name="AttemptCount">How many tries it has had.</param>
/// <param name="NextAttemptAt">When its next try is due, or null when it is final.</param>
internal sealed record WebhookDeliveryBody(
    WebhookMessageId Id, string EventType, string Status, int? ResponseStatus, string? Error, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt,
    int AttemptCount, DateTimeOffset? NextAttemptAt)
{
    public static WebhookDeliveryBody? From(StoredDelivery? delivery) => delivery is null
        ? null
        : new(delivery.Id, delivery.EventType, delivery.Status, delivery.ResponseStatus, delivery.Error, delivery.CreatedAt, delivery.CompletedAt,
            delivery.AttemptCount, delivery.NextAttemptAt);
}

/// <summary>A webhook endpoint. Never its secret.</summary>
/// <param name="Id">The webhook; starts with <c>whk_</c>.</param>
/// <param name="Url">Where it posts.</param>
/// <param name="Events">Its event patterns, as sent.</param>
/// <param name="Description">Its note, or null.</param>
/// <param name="Enabled">Whether it receives events.</param>
/// <param name="SecretRotatedAt">When its secret was last rotated, or null for never.</param>
/// <param name="PreviousSecretExpiresAt">Until when the old secret still signs beside the new one, or null when no old secret does.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When it last changed.</param>
/// <param name="LastDelivery">Its newest message, tests included, or null when it has none.</param>
/// <param name="DisabledReason"><c>failing</c> when it turned itself off after failing for <c>Webhooks:DisableAfter</c>, else null.</param>
/// <param name="FailingSince">Since when its tries have failed with no success, or null while it is healthy.</param>
internal sealed record WebhookBody(
    WebhookId Id,
    string Url,
    IReadOnlyList<string> Events,
    string? Description,
    bool Enabled,
    DateTimeOffset? SecretRotatedAt,
    DateTimeOffset? PreviousSecretExpiresAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    WebhookDeliveryBody? LastDelivery,
    string? DisabledReason,
    DateTimeOffset? FailingSince)
{
    public static WebhookBody From(StoredWebhook webhook, StoredDelivery? last, DateTimeOffset now) => new(
        webhook.Id, webhook.Url, webhook.Events, webhook.Description, webhook.Enabled, webhook.SecretRotatedAt, webhook.LivePreviousUntil(now),
        webhook.CreatedAt, webhook.UpdatedAt, WebhookDeliveryBody.From(last), webhook.DisabledReason, webhook.FailingSince);
}

/// <summary>A webhook endpoint with its signing secret, shown this once.</summary>
/// <param name="Id">The webhook; starts with <c>whk_</c>.</param>
/// <param name="Url">Where it posts.</param>
/// <param name="Events">Its event patterns, as sent.</param>
/// <param name="Description">Its note, or null.</param>
/// <param name="Enabled">Whether it receives events.</param>
/// <param name="SecretRotatedAt">When its secret was last rotated, or null for never.</param>
/// <param name="PreviousSecretExpiresAt">Until when the old secret still signs beside the new one, or null when no old secret does.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When it last changed.</param>
/// <param name="LastDelivery">Its newest message, tests included, or null when it has none.</param>
/// <param name="DisabledReason"><c>failing</c> when it turned itself off after failing for <c>Webhooks:DisableAfter</c>, else null.</param>
/// <param name="FailingSince">Since when its tries have failed with no success, or null while it is healthy.</param>
/// <param name="Secret">The signing secret, <c>whsec_</c> and the base64 of 32 bytes, shown only in this answer; null in a dry run and to an agent caller (spec 0067). Verify each delivery's <c>webhook-signature</c> with it.</param>
internal sealed record WebhookWithSecretBody(
    WebhookId Id,
    string Url,
    IReadOnlyList<string> Events,
    string? Description,
    bool Enabled,
    DateTimeOffset? SecretRotatedAt,
    DateTimeOffset? PreviousSecretExpiresAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    WebhookDeliveryBody? LastDelivery,
    string? DisabledReason,
    DateTimeOffset? FailingSince,
    string? Secret)
{
    public static WebhookWithSecretBody From(StoredWebhook webhook, StoredDelivery? last, DateTimeOffset now, string? secret) => new(
        webhook.Id, webhook.Url, webhook.Events, webhook.Description, webhook.Enabled, webhook.SecretRotatedAt, webhook.LivePreviousUntil(now),
        webhook.CreatedAt, webhook.UpdatedAt, WebhookDeliveryBody.From(last), webhook.DisabledReason, webhook.FailingSince, secret);
}

/// <summary>An event type a webhook can receive.</summary>
/// <param name="Type">The type, such as <c>db.row.created</c>.</param>
/// <param name="Summary">One line on when it is sent.</param>
/// <param name="Resource">The nouns a topic puts in the middle, such as <c>bucket</c> or <c>database.table</c>, or null when the topic is the type.</param>
/// <param name="Topic">An example topic: the type with each <c>&lt;noun&gt;</c> in the middle, such as <c>db.&lt;database&gt;.&lt;table&gt;.created</c>, or the type.</param>
internal sealed record WebhookEventTypeBody(string Type, string Summary, string? Resource, string Topic);

/// <summary>The event types a webhook can receive, in a fixed order.</summary>
/// <param name="Data">The types.</param>
internal sealed record WebhookEventTypeList(IReadOnlyList<WebhookEventTypeBody> Data);
