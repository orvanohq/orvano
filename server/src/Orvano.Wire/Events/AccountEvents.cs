using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The Auth module's events (spec 0010, "Events"). No payload carries an email, a password or a token.

/// <summary>The payload of the <c>instance.claimed</c> event.</summary>
/// <param name="AccountId">The account that claimed the instance: its first admin.</param>
/// <param name="OrganizationName">The organization name typed on the setup form, trimmed.</param>
public sealed record InstanceClaimed(AccountId AccountId, string OrganizationName)
{
    /// <summary>The event type and audit action: <c>instance.claimed</c>.</summary>
    public const string Type = "instance.claimed";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<InstanceClaimed> Definition { get; } = new(
        Type,
        "The instance was claimed",
        "Sent once in the life of an instance, when the first person enters the setup token and becomes its admin. The organization is created right after it.",
        OrvanoJsonContext.Default.InstanceClaimed);
}

/// <summary>The payload of the <c>account.signed_in</c> event.</summary>
/// <param name="AccountId">The account.</param>
/// <param name="SessionId">The new session.</param>
/// <param name="SessionsEnded">Sessions ended by this sign in: one replaced by it, and one pushed out by the cap.</param>
public sealed record AccountSignedIn(AccountId AccountId, AccountSessionId SessionId, int SessionsEnded)
{
    /// <summary>The event type and audit action: <c>account.signed_in</c>.</summary>
    public const string Type = "account.signed_in";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<AccountSignedIn> Definition { get; } = new(
        Type,
        "Someone signed in to the console",
        "Sent when an account signs in to the console or claims the instance, and a new session starts.",
        OrvanoJsonContext.Default.AccountSignedIn);
}

/// <summary>The payload of the <c>account.signed_out</c> event.</summary>
/// <param name="AccountId">The account.</param>
/// <param name="All">Whether every session of the account was ended, not only the caller's.</param>
/// <param name="SessionsEnded">How many sessions were ended.</param>
public sealed record AccountSignedOut(AccountId AccountId, bool All, int SessionsEnded)
{
    /// <summary>The event type and audit action: <c>account.signed_out</c>.</summary>
    public const string Type = "account.signed_out";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<AccountSignedOut> Definition { get; } = new(
        Type,
        "Someone signed out of the console",
        "Sent when an account signs out of the console, from one session or from every device.",
        OrvanoJsonContext.Default.AccountSignedOut);
}

/// <summary>The payload of the <c>account.updated</c> event.</summary>
/// <param name="AccountId">The account.</param>
/// <param name="Fields">The changed fields, such as <c>name</c>.</param>
public sealed record AccountUpdated(AccountId AccountId, IReadOnlyList<string> Fields)
{
    /// <summary>The event type and audit action: <c>account.updated</c>.</summary>
    public const string Type = "account.updated";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<AccountUpdated> Definition { get; } = new(
        Type,
        "An account was changed",
        "Sent when an account changes its own details, such as its name. A password change sends `account.password_changed` instead.",
        OrvanoJsonContext.Default.AccountUpdated);
}

/// <summary>The payload of the <c>account.password_changed</c> event.</summary>
/// <param name="AccountId">The account.</param>
/// <param name="SessionsEnded">How many sessions the change ended, the caller's own included.</param>
public sealed record AccountPasswordChanged(AccountId AccountId, int SessionsEnded)
{
    /// <summary>The event type and audit action: <c>account.password_changed</c>.</summary>
    public const string Type = "account.password_changed";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<AccountPasswordChanged> Definition { get; } = new(
        Type,
        "An account changed its password",
        "Sent when an account changes its own password in the console. Every other session of the account ends.",
        OrvanoJsonContext.Default.AccountPasswordChanged);
}

/// <summary>The payload of the <c>account.password_reset</c> event.</summary>
/// <param name="AccountId">The account.</param>
/// <param name="SessionsEnded">How many sessions the reset ended.</param>
/// <param name="Via">How the password was reset: <c>email</c> (an emailed reset link) or <c>command</c> (the <c>account reset-password</c> host command).</param>
public sealed record AccountPasswordReset(AccountId AccountId, int SessionsEnded, string Via)
{
    /// <summary>The event type and audit action: <c>account.password_reset</c>.</summary>
    public const string Type = "account.password_reset";

    /// <summary><see cref="Via"/> for a reset through an emailed link.</summary>
    public const string ViaEmail = "email";

    /// <summary><see cref="Via"/> for a reset with the host command.</summary>
    public const string ViaCommand = "command";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<AccountPasswordReset> Definition { get; } = new(
        Type,
        "An account password was reset",
        "Sent when an account's password is reset, through an emailed reset link (`via: email`) or on the server with the `account reset-password` command (`via: command`). Every session of the account ends.",
        OrvanoJsonContext.Default.AccountPasswordReset);
}

/// <summary>The payload of the <c>account.password_reset_requested</c> event.</summary>
/// <param name="AccountId">The account a reset link was emailed to.</param>
/// <param name="EmailId">The reset email.</param>
/// <param name="ExpiresAt">When the link stops working.</param>
public sealed record AccountPasswordResetRequested(AccountId AccountId, EmailId EmailId, DateTimeOffset ExpiresAt)
{
    /// <summary>The event type and audit action: <c>account.password_reset_requested</c>.</summary>
    public const string Type = "account.password_reset_requested";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<AccountPasswordResetRequested> Definition { get; } = new(
        Type,
        "A password reset link was emailed to an account",
        "Sent when someone asks for a password reset for a console account from the sign in page and a reset link is queued for its email. Not sent for an email no account has, nor again within 15 minutes.",
        OrvanoJsonContext.Default.AccountPasswordResetRequested);
}
