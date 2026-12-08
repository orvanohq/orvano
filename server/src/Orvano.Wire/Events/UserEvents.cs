using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The user, session and signing key events of spec 0016 ("Events"). None carries a token, a hash or key material.

/// <summary>The payload of the <c>user.created</c> event.</summary>
/// <param name="UserId">The new user.</param>
/// <param name="ProjectId">The project the user belongs to.</param>
/// <param name="Email">The email as given, trimmed, or <see langword="null"/> when the user has none.</param>
public sealed record UserCreated(UserId UserId, ProjectId ProjectId, string? Email)
{
    /// <summary>The event type and audit action: <c>user.created</c>.</summary>
    public const string Type = "user.created";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<UserCreated> Definition { get; } = new(
        Type,
        "A user was created",
        "Sent when an end user is created: by a server key, by signing up with an email and a password, or by a first sign in with a magic link, a passcode, Google or Apple. Its audit row records only whether an email and a password were set, never the email.",
        OrvanoJsonContext.Default.UserCreated);
}

/// <summary>The payload of the <c>user_session.created</c> event.</summary>
/// <param name="SessionId">The new session.</param>
/// <param name="UserId">The user it signs in.</param>
/// <param name="ProjectId">The project.</param>
/// <param name="SignInMethod">How the user signed in: <c>server</c> (a server key started it), <c>password</c>, <c>magic_link</c>, <c>passcode</c>, <c>google</c> or <c>apple</c>.</param>
public sealed record UserSessionCreated(UserSessionId SessionId, UserId UserId, ProjectId ProjectId, string SignInMethod)
{
    /// <summary>The event type and audit action: <c>user_session.created</c>.</summary>
    public const string Type = "user_session.created";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<UserSessionCreated> Definition { get; } = new(
        Type,
        "A user signed in",
        "Sent when a session starts for an end user, by any sign in method. A refresh sends nothing.",
        OrvanoJsonContext.Default.UserSessionCreated);
}

/// <summary>The payload of the <c>user_session.ended</c> event.</summary>
/// <param name="SessionId">The session, now gone.</param>
/// <param name="UserId">The user it signed in.</param>
/// <param name="ProjectId">The project.</param>
/// <param name="Reason">
/// Why it ended: <c>signed_out</c>, <c>signed_out_everywhere</c>, <c>ended_by_server</c>, <c>refresh_token_reused</c>,
/// <c>evicted</c>, <c>password_reset</c>, <c>password_changed</c>, <c>password_cleared</c>, <c>password_set</c> or <c>blocked</c>. An expired session is removed with no event.
/// </param>
public sealed record UserSessionEnded(UserSessionId SessionId, UserId UserId, ProjectId ProjectId, string Reason)
{
    /// <summary>The event type and audit action: <c>user_session.ended</c>.</summary>
    public const string Type = "user_session.ended";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<UserSessionEnded> Definition { get; } = new(
        Type,
        "A user session ended",
        "Sent when a session ends before it expires: a sign out, a sign out everywhere, a server key ending the user's sessions, a refresh token used twice, the oldest session evicted at the cap, a password reset or change, a passwordless sign in that cleared a password set before the email was verified, a server key or console member setting or clearing the password, or blocking the user. Its access tokens are refused from the next request.",
        OrvanoJsonContext.Default.UserSessionEnded);
}

/// <summary>The payload of the <c>signing_key.superseded</c> event.</summary>
/// <param name="SigningKeyId">The key that was current; its text is its <c>kid</c>.</param>
/// <param name="ProjectId">The project.</param>
/// <param name="RetiresAt">When it stops verifying tokens and leaves the JWKS.</param>
public sealed record SigningKeySuperseded(SigningKeyId SigningKeyId, ProjectId ProjectId, DateTimeOffset RetiresAt)
{
    /// <summary>The event type and audit action: <c>signing_key.superseded</c>.</summary>
    public const string Type = "signing_key.superseded";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<SigningKeySuperseded> Definition { get; } = new(
        Type,
        "A signing key was replaced",
        "Sent when a rotation makes a new current key. The old key keeps verifying tokens until `retires_at`, then leaves the JWKS.",
        OrvanoJsonContext.Default.SigningKeySuperseded);
}

/// <summary>The payload of the <c>signing_key.revoked</c> event.</summary>
/// <param name="SigningKeyId">The key, now gone.</param>
/// <param name="ProjectId">The project.</param>
public sealed record SigningKeyRevoked(SigningKeyId SigningKeyId, ProjectId ProjectId)
{
    /// <summary>The event type and audit action: <c>signing_key.revoked</c>.</summary>
    public const string Type = "signing_key.revoked";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<SigningKeyRevoked> Definition { get; } = new(
        Type,
        "A signing key was revoked",
        "Sent when a key is deleted before it retires, by a revoke or by a rotation with `revoke_previous`. Access tokens it signed are refused from the next request.",
        OrvanoJsonContext.Default.SigningKeyRevoked);
}
