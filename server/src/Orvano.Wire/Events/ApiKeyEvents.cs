using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The API key events of spec 0013 ("Events"). No payload ever holds a secret or its hash.

/// <summary>The payload of the <c>api_key.created</c> event.</summary>
/// <param name="ApiKeyId">The new key.</param>
/// <param name="ProjectId">The project it belongs to.</param>
/// <param name="Name">Its name.</param>
/// <param name="Scopes">Its scopes, in list order.</param>
/// <param name="ExpiresAt">When it expires, or <see langword="null"/> for never.</param>
/// <param name="RolledFromId">The key it replaced in a roll, or <see langword="null"/> for a create.</param>
public sealed record ApiKeyCreated(ApiKeyId ApiKeyId, ProjectId ProjectId, string Name, IReadOnlyList<string> Scopes, DateTimeOffset? ExpiresAt, ApiKeyId? RolledFromId)
{
    /// <summary>The event type and audit action: <c>api_key.created</c>.</summary>
    public const string EventType = "api_key.created";

    /// <summary>The event's definition, registered by the Projects module.</summary>
    public static EventDefinition<ApiKeyCreated> Definition { get; } = new(
        EventType,
        "An API key was created",
        "Sent when a developer or admin creates a server key, and for the new key of a roll. It never carries the secret.",
        OrvanoJsonContext.Default.ApiKeyCreated);
}

/// <summary>The payload of the <c>api_key.renamed</c> event.</summary>
/// <param name="ApiKeyId">The key.</param>
/// <param name="ProjectId">The project it belongs to.</param>
/// <param name="Name">The new name.</param>
/// <param name="PreviousName">The name before.</param>
public sealed record ApiKeyRenamed(ApiKeyId ApiKeyId, ProjectId ProjectId, string Name, string PreviousName)
{
    /// <summary>The event type and audit action: <c>api_key.renamed</c>.</summary>
    public const string EventType = "api_key.renamed";

    /// <summary>The event's definition, registered by the Projects module.</summary>
    public static EventDefinition<ApiKeyRenamed> Definition { get; } = new(
        EventType,
        "An API key was renamed",
        "Sent when a developer or admin gives a key a new name. The name is the only thing about a key that can change.",
        OrvanoJsonContext.Default.ApiKeyRenamed);
}

/// <summary>The payload of the <c>api_key.revoked</c> event.</summary>
/// <param name="ApiKeyId">The key.</param>
/// <param name="ProjectId">The project it belongs to.</param>
/// <param name="Name">Its name.</param>
public sealed record ApiKeyRevoked(ApiKeyId ApiKeyId, ProjectId ProjectId, string Name)
{
    /// <summary>The event type and audit action: <c>api_key.revoked</c>.</summary>
    public const string EventType = "api_key.revoked";

    /// <summary>The event's definition, registered by the Projects module.</summary>
    public static EventDefinition<ApiKeyRevoked> Definition { get; } = new(
        EventType,
        "An API key was revoked",
        "Sent when a developer or admin revokes a key. The very next request with it is refused, in every process.",
        OrvanoJsonContext.Default.ApiKeyRevoked);
}

/// <summary>The payload of the <c>api_key.rolled</c> event.</summary>
/// <param name="ApiKeyId">The old key.</param>
/// <param name="ProjectId">The project it belongs to.</param>
/// <param name="RolledToId">The new key that replaces it.</param>
/// <param name="ExpiresAt">The old key's new expiry: the end of its grace period, or its own sooner expiry.</param>
public sealed record ApiKeyRolled(ApiKeyId ApiKeyId, ProjectId ProjectId, ApiKeyId RolledToId, DateTimeOffset ExpiresAt)
{
    /// <summary>The event type and audit action: <c>api_key.rolled</c>.</summary>
    public const string EventType = "api_key.rolled";

    /// <summary>The event's definition, registered by the Projects module.</summary>
    public static EventDefinition<ApiKeyRolled> Definition { get; } = new(
        EventType,
        "An API key was rolled",
        "Sent when a developer or admin replaces a key with a new one. The old key keeps working until `expires_at`. An `api_key.created` for the new key is sent in the same change.",
        OrvanoJsonContext.Default.ApiKeyRolled);
}
