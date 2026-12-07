using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The magic link and passcode events of spec 0021 ("Events"). None carries an email address, a token, a code or a link.

/// <summary>The payload of the <c>magic_link.requested</c> event.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="UserId">The user who has the email, or <see langword="null"/> when no user has it yet.</param>
/// <param name="EmailId">The queued email (its row in <c>email_message.list</c>).</param>
/// <param name="ExpiresAt">When the link stops working.</param>
/// <param name="CreateUser">Whether using the link may create a user for the email.</param>
public sealed record MagicLinkRequested(ProjectId ProjectId, UserId? UserId, EmailId EmailId, DateTimeOffset ExpiresAt, bool CreateUser)
{
    /// <summary>The event type and audit action: <c>magic_link.requested</c>.</summary>
    public const string Type = "magic_link.requested";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<MagicLinkRequested> Definition { get; } = new(
        Type,
        "A sign in link was emailed",
        "Sent when someone asks for a magic link and Orvano queues the email. The user is null when no user has the email yet; using the link creates one when create_user is true. A newer link replaces the older one.",
        OrvanoJsonContext.Default.MagicLinkRequested);
}

/// <summary>The payload of the <c>passcode.requested</c> event.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="UserId">The user who has the email, or <see langword="null"/> when no user has it yet.</param>
/// <param name="EmailId">The queued email (its row in <c>email_message.list</c>).</param>
/// <param name="ExpiresAt">When the code stops working.</param>
/// <param name="CreateUser">Whether using the code may create a user for the email.</param>
public sealed record PasscodeRequested(ProjectId ProjectId, UserId? UserId, EmailId EmailId, DateTimeOffset ExpiresAt, bool CreateUser)
{
    /// <summary>The event type and audit action: <c>passcode.requested</c>.</summary>
    public const string Type = "passcode.requested";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<PasscodeRequested> Definition { get; } = new(
        Type,
        "A sign in code was emailed",
        "Sent when someone asks for a one time passcode and Orvano queues the email. The user is null when no user has the email yet; using the code creates one when create_user is true. A newer code replaces the older one.",
        OrvanoJsonContext.Default.PasscodeRequested);
}
