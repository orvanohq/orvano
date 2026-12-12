using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The webhook events of spec 0057. Two parts and no resource; the audit row names the webhook. None holds a secret, a
// body or a query string: a URL's query is replaced by ?redacted, since a receiver may keep a token there.

/// <summary>A webhook endpoint was created (spec 0057).</summary>
/// <param name="WebhookId">The new endpoint.</param>
/// <param name="Url">Where it posts, with any query string replaced by <c>?redacted</c>.</param>
/// <param name="Events">Its event patterns, as sent.</param>
/// <param name="Enabled">Whether it receives events.</param>
public sealed record WebhookCreated(WebhookId WebhookId, string Url, IReadOnlyList<string> Events, bool Enabled)
{
    /// <summary>The event type.</summary>
    public const string Type = "webhook.created";

    /// <summary>The definition.</summary>
    public static EventDefinition<WebhookCreated> Definition { get; } = new(
        Type,
        "A webhook was created",
        "Sent when a project gains a webhook endpoint, with its URL (query redacted), its event patterns and whether it is on. The signing secret is never in the event.",
        OrvanoJsonContext.Default.WebhookCreated);
}

/// <summary>A webhook endpoint changed (spec 0057).</summary>
/// <param name="WebhookId">The endpoint.</param>
/// <param name="Changed">The fields that changed: <c>url</c>, <c>events</c>, <c>description</c>, <c>enabled</c>.</param>
public sealed record WebhookUpdated(WebhookId WebhookId, IReadOnlyList<string> Changed)
{
    /// <summary>The event type.</summary>
    public const string Type = "webhook.updated";

    /// <summary>The definition.</summary>
    public static EventDefinition<WebhookUpdated> Definition { get; } = new(
        Type,
        "A webhook changed",
        "Sent when a webhook endpoint's URL, event patterns, description or on and off state changes, naming the fields that changed. The audit row holds the values.",
        OrvanoJsonContext.Default.WebhookUpdated);
}

/// <summary>A webhook endpoint was deleted, with its messages (spec 0057).</summary>
/// <param name="WebhookId">The endpoint.</param>
public sealed record WebhookDeleted(WebhookId WebhookId)
{
    /// <summary>The event type.</summary>
    public const string Type = "webhook.deleted";

    /// <summary>The definition.</summary>
    public static EventDefinition<WebhookDeleted> Definition { get; } = new(
        Type,
        "A webhook was deleted",
        "Sent when a webhook endpoint is deleted. Its pending messages are never sent.",
        OrvanoJsonContext.Default.WebhookDeleted);
}

/// <summary>A webhook endpoint's signing secret was rotated (spec 0057).</summary>
/// <param name="WebhookId">The endpoint.</param>
/// <param name="PreviousSecretExpiresAt">Until when the old secret also signs, or <see langword="null"/> when it stopped at once.</param>
public sealed record WebhookSecretRotated(WebhookId WebhookId, DateTimeOffset? PreviousSecretExpiresAt)
{
    /// <summary>The event type.</summary>
    public const string Type = "webhook.secret_rotated";

    /// <summary>The definition.</summary>
    public static EventDefinition<WebhookSecretRotated> Definition { get; } = new(
        Type,
        "A webhook secret was rotated",
        "Sent when a webhook endpoint gets a new signing secret. Until previous_secret_expires_at, deliveries carry a signature under each secret. Neither secret is in the event.",
        OrvanoJsonContext.Default.WebhookSecretRotated);
}

// The events of spec 0058. None is deliverable, and none holds a body, a header, an answer or a secret.

/// <summary>A webhook turned itself off after failing for too long (spec 0058).</summary>
/// <param name="WebhookId">The endpoint.</param>
/// <param name="Reason">Why: <c>failing</c>.</param>
/// <param name="FailingSince">Since when its tries failed with no success.</param>
/// <param name="LastError">The error of the try that ended the last message, such as <c>http_status</c>.</param>
public sealed record WebhookDisabled(WebhookId WebhookId, string Reason, DateTimeOffset FailingSince, string? LastError)
{
    /// <summary>The event type.</summary>
    public const string Type = "webhook.disabled";

    /// <summary>The definition.</summary>
    public static EventDefinition<WebhookDisabled> Definition { get; } = new(
        Type,
        "A webhook turned itself off",
        "Sent when a webhook endpoint has failed with no success for Webhooks:DisableAfter and turns itself off. Its open messages are canceled and the organization's admins get an email. The actor is the system.",
        OrvanoJsonContext.Default.WebhookDisabled);
}

/// <summary>A member or agent replayed one webhook message (spec 0058).</summary>
/// <param name="WebhookId">The endpoint.</param>
/// <param name="MessageId">The message, sent again with the same <c>webhook-id</c>.</param>
public sealed record WebhookMessageReplayed(WebhookId WebhookId, WebhookMessageId MessageId)
{
    /// <summary>The event type.</summary>
    public const string Type = "webhook_message.replayed";

    /// <summary>The definition.</summary>
    public static EventDefinition<WebhookMessageReplayed> Definition { get; } = new(
        Type,
        "A webhook message was replayed",
        "Sent when a finished webhook message is reopened for one more try, with the same webhook-id and body, to the endpoint's current URL.",
        OrvanoJsonContext.Default.WebhookMessageReplayed);
}

/// <summary>A member or agent recovered a webhook's failed messages (spec 0058).</summary>
/// <param name="WebhookId">The endpoint.</param>
/// <param name="Since">The start of the range, inclusive.</param>
/// <param name="Until">The end of the range, exclusive.</param>
/// <param name="Replayed">How many messages were reopened.</param>
public sealed record WebhookRecovered(WebhookId WebhookId, DateTimeOffset Since, DateTimeOffset Until, int Replayed)
{
    /// <summary>The event type.</summary>
    public const string Type = "webhook.recovered";

    /// <summary>The definition.</summary>
    public static EventDefinition<WebhookRecovered> Definition { get; } = new(
        Type,
        "A webhook's failed messages were recovered",
        "Sent when the failed and canceled messages a webhook made in a time range are reopened for one more try each.",
        OrvanoJsonContext.Default.WebhookRecovered);
}

/// <summary>A member or agent sent a test event to a webhook (spec 0058).</summary>
/// <param name="WebhookId">The endpoint.</param>
/// <param name="MessageId">The test message.</param>
public sealed record WebhookTestSent(WebhookId WebhookId, WebhookMessageId MessageId)
{
    /// <summary>The event type.</summary>
    public const string Type = "webhook.test_sent";

    /// <summary>The definition.</summary>
    public static EventDefinition<WebhookTestSent> Definition { get; } = new(
        Type,
        "A webhook test event was sent",
        "Sent when a test message of type webhook.test is made for a webhook. It is tried once and never changes the webhook's health.",
        OrvanoJsonContext.Default.WebhookTestSent);
}
