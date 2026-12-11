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
