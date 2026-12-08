using System.Text.Json;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The user management events of spec 0027. None carries a password; only user.deleted carries an email, for the
// Email module's cleanup, as spec 0016 allows user.created to.

/// <summary>The payload of the <c>user.updated</c> event.</summary>
/// <param name="UserId">The user.</param>
/// <param name="ProjectId">The project.</param>
/// <param name="Changed">The fields that changed, sorted: <c>blocked</c>, <c>email</c>, <c>email_verified</c>, <c>labels</c> and <c>password</c>.</param>
/// <param name="Labels">The user's labels after the change, sorted.</param>
/// <param name="Blocked">Whether the user is blocked after the change.</param>
public sealed record UserUpdated(UserId UserId, ProjectId ProjectId, IReadOnlyList<string> Changed, IReadOnlyList<string> Labels, bool Blocked)
{
    /// <summary>The event type and audit action: <c>user.updated</c>.</summary>
    public const string Type = "user.updated";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<UserUpdated> Definition { get; } = new(
        Type,
        "A user was changed",
        "Sent when a server key or a console member changes a user: their labels, email, verified state, password, or blocks or unblocks them. `changed` names what changed. Never carries the email or the password; its audit row says only that the email changed and whether a password was set or cleared.",
        OrvanoJsonContext.Default.UserUpdated);
}

/// <summary>The payload of the <c>user.deleted</c> event.</summary>
/// <param name="UserId">The user, now gone.</param>
/// <param name="ProjectId">The project.</param>
/// <param name="Email">The user's email when they were deleted, or <see langword="null"/> when they had none, so modules can remove rows sent to it.</param>
/// <param name="SessionsEnded">How many sessions ended with the user.</param>
public sealed record UserDeleted(UserId UserId, ProjectId ProjectId, string? Email, int SessionsEnded)
{
    /// <summary>The event type and audit action: <c>user.deleted</c>.</summary>
    public const string Type = "user.deleted";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<UserDeleted> Definition { get; } = new(
        Type,
        "A user was deleted",
        "Sent when a server key or a console member deletes a user. Their sessions, email links, sign in codes and Google or Apple accounts go with them, with no event of their own; the Email module then deletes the emails sent to them. Its audit row holds only the number of sessions ended, never the email.",
        OrvanoJsonContext.Default.UserDeleted);
}

/// <summary>The payload of the <c>user.identity_removed</c> event.</summary>
/// <param name="UserId">The user.</param>
/// <param name="ProjectId">The project.</param>
/// <param name="IdentityId">The identity, now gone.</param>
/// <param name="Provider"><c>google</c> or <c>apple</c>.</param>
public sealed record UserIdentityRemoved(UserId UserId, ProjectId ProjectId, UserIdentityId IdentityId, string Provider)
{
    /// <summary>The event type and audit action: <c>user.identity_removed</c>.</summary>
    public const string Type = "user.identity_removed";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<UserIdentityRemoved> Definition { get; } = new(
        Type,
        "A Google or Apple account was removed from a user",
        "Sent when a server key or a console member removes one of a user's Google or Apple accounts. A later sign in with that account links again under the usual rules.",
        OrvanoJsonContext.Default.UserIdentityRemoved);
}

/// <summary>The payload of the <c>sign_in_methods.updated</c> event.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="Changed">The switches that changed, sorted: <c>magic_link</c>, <c>passcode</c>, <c>password</c> and <c>sign_up</c>.</param>
/// <param name="Before">Each changed switch before the change, by name.</param>
/// <param name="After">Each changed switch after the change, by name.</param>
public sealed record SignInMethodsUpdated(
    ProjectId ProjectId,
    IReadOnlyList<string> Changed,
    IReadOnlyDictionary<string, JsonElement> Before,
    IReadOnlyDictionary<string, JsonElement> After)
{
    /// <summary>The event type and audit action: <c>sign_in_methods.updated</c>.</summary>
    public const string Type = "sign_in_methods.updated";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<SignInMethodsUpdated> Definition { get; } = new(
        Type,
        "A project's sign in methods changed",
        "Sent when a member turns email and password, magic link or passcode sign in on or off, or opens or closes new sign ups, on the console's Sign in methods page. Only the switches that changed are named, with their values before and after.",
        OrvanoJsonContext.Default.SignInMethodsUpdated);
}
