using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The email and password events of spec 0018 ("Events"). None carries a password, a hash, a token or a link.

/// <summary>The payload of the <c>user.verification_requested</c> event.</summary>
/// <param name="UserId">The user whose email the link proves.</param>
/// <param name="ProjectId">The project.</param>
/// <param name="EmailId">The queued email (its row in <c>email_message.list</c>).</param>
/// <param name="ExpiresAt">When the link stops working.</param>
public sealed record UserVerificationRequested(UserId UserId, ProjectId ProjectId, EmailId EmailId, DateTimeOffset ExpiresAt)
{
    /// <summary>The event type and audit action: <c>user.verification_requested</c>.</summary>
    public const string Type = "user.verification_requested";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<UserVerificationRequested> Definition { get; } = new(
        Type,
        "A verification email was queued",
        "Sent when a sign up with a `redirect_url`, or a user asking again, queues an email whose link proves the user's email. A newer link replaces the older one.",
        OrvanoJsonContext.Default.UserVerificationRequested);
}

/// <summary>The payload of the <c>user.email_verified</c> event.</summary>
/// <param name="UserId">The user.</param>
/// <param name="ProjectId">The project.</param>
/// <param name="Via">How the email was proven: <c>link</c> (a verification link) or <c>password_reset</c> (a completed reset).</param>
public sealed record UserEmailVerified(UserId UserId, ProjectId ProjectId, string Via)
{
    /// <summary>The event type and audit action: <c>user.email_verified</c>.</summary>
    public const string Type = "user.email_verified";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<UserEmailVerified> Definition { get; } = new(
        Type,
        "A user verified their email",
        "Sent when a user proves their email, from a verification link or by completing a password reset. It proves the inbox, not who set the password.",
        OrvanoJsonContext.Default.UserEmailVerified);
}

/// <summary>The payload of the <c>user.password_reset_requested</c> event.</summary>
/// <param name="UserId">The user the reset is for.</param>
/// <param name="ProjectId">The project.</param>
/// <param name="EmailId">The queued email.</param>
/// <param name="ExpiresAt">When the link stops working.</param>
public sealed record UserPasswordResetRequested(UserId UserId, ProjectId ProjectId, EmailId EmailId, DateTimeOffset ExpiresAt)
{
    /// <summary>The event type and audit action: <c>user.password_reset_requested</c>.</summary>
    public const string Type = "user.password_reset_requested";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<UserPasswordResetRequested> Definition { get; } = new(
        Type,
        "A password reset email was queued",
        "Sent when someone asks for a password reset for an email a user of the project has. An email no user has sends nothing. A newer link replaces the older one.",
        OrvanoJsonContext.Default.UserPasswordResetRequested);
}

/// <summary>The payload of the <c>user.password_changed</c> event.</summary>
/// <param name="UserId">The user.</param>
/// <param name="ProjectId">The project.</param>
/// <param name="Reason">Why: <c>reset</c> (an emailed link) or <c>change</c> (the signed in user).</param>
/// <param name="SessionsEnded">How many of the user's sessions the change ended.</param>
public sealed record UserPasswordChanged(UserId UserId, ProjectId ProjectId, string Reason, int SessionsEnded)
{
    /// <summary>The event type and audit action: <c>user.password_changed</c>.</summary>
    public const string Type = "user.password_changed";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<UserPasswordChanged> Definition { get; } = new(
        Type,
        "A user's password changed",
        "Sent when a user sets a new password, by a reset (which ends every session of the user) or a change (which ends every other session).",
        OrvanoJsonContext.Default.UserPasswordChanged);
}
