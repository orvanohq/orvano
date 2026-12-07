using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The Google and Apple sign in events of spec 0022 ("Events"). None holds a client secret, a private key, a code, a
// token, a provider subject or an end user's email.

/// <summary>The payload of the <c>user.identity_linked</c> event.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="UserId">The user the identity now belongs to.</param>
/// <param name="IdentityId">The new identity.</param>
/// <param name="Provider"><c>google</c> or <c>apple</c>.</param>
/// <param name="NewUser">Whether this sign in also created the user; <see langword="false"/> when it joined an existing user by a verified email.</param>
public sealed record UserIdentityLinked(ProjectId ProjectId, UserId UserId, UserIdentityId IdentityId, string Provider, bool NewUser)
{
    /// <summary>The event type and audit action: <c>user.identity_linked</c>.</summary>
    public const string Type = "user.identity_linked";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<UserIdentityLinked> Definition { get; } = new(
        Type,
        "A Google or Apple account was linked to a user",
        "Sent when a user's first sign in with a Google or Apple account adds that account to the user: either to a new user (new_user is true) or to the existing user whose email the provider verified. Later sign ins with the same account send only user_session.created.",
        OrvanoJsonContext.Default.UserIdentityLinked);
}

/// <summary>The payload of the <c>oauth_provider.updated</c> event.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="Provider"><c>google</c> or <c>apple</c>.</param>
/// <param name="Enabled">Whether users can sign in with it.</param>
/// <param name="ClientId">The Google client ID or the Apple Services ID.</param>
/// <param name="Changed">The names of the fields this save changed.</param>
public sealed record OAuthProviderUpdated(ProjectId ProjectId, string Provider, bool Enabled, string ClientId, IReadOnlyList<string> Changed)
{
    /// <summary>The event type and audit action: <c>oauth_provider.updated</c>.</summary>
    public const string Type = "oauth_provider.updated";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<OAuthProviderUpdated> Definition { get; } = new(
        Type,
        "A sign in provider was saved",
        "Sent when a member saves the project's Google or Apple sign in settings, the first time or as a change. The client secret and the private key are never in the payload.",
        OrvanoJsonContext.Default.OAuthProviderUpdated);
}

/// <summary>The payload of the <c>oauth_provider.deleted</c> event.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="Provider"><c>google</c> or <c>apple</c>.</param>
public sealed record OAuthProviderDeleted(ProjectId ProjectId, string Provider)
{
    /// <summary>The event type and audit action: <c>oauth_provider.deleted</c>.</summary>
    public const string Type = "oauth_provider.deleted";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<OAuthProviderDeleted> Definition { get; } = new(
        Type,
        "A sign in provider was removed",
        "Sent when a member removes the project's Google or Apple sign in settings. Users can no longer sign in with that provider; their identities stay.",
        OrvanoJsonContext.Default.OAuthProviderDeleted);
}
