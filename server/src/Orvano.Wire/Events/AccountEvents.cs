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
/// <param name="SessionsEnded">Sessions ended by this sign in: one replaced by it, and those pushed out by the cap.</param>
/// <param name="Via"><c>console</c> for a console session, <c>cli</c> for a CLI login (spec 0031).</param>
/// <param name="ClientName">The CLI's client name, such as <c>orvano CLI on mbp</c>; <see langword="null"/> for the console.</param>
/// <param name="EndedClientNames">The client names of the CLI logins the cap ended; empty for the console.</param>
public sealed record AccountSignedIn(AccountId AccountId, AccountSessionId SessionId, int SessionsEnded, string Via, string? ClientName, IReadOnlyList<string> EndedClientNames)
{
    /// <summary>The event type and audit action: <c>account.signed_in</c>.</summary>
    public const string Type = "account.signed_in";

    /// <summary>The <see cref="Via"/> of a console sign in.</summary>
    public const string ViaConsole = "console";

    /// <summary>The <see cref="Via"/> of a CLI sign in (spec 0031).</summary>
    public const string ViaCli = "cli";

    /// <summary>A console sign in.</summary>
    public static AccountSignedIn Console(AccountId accountId, AccountSessionId sessionId, int sessionsEnded) =>
        new(accountId, sessionId, sessionsEnded, ViaConsole, null, []);

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<AccountSignedIn> Definition { get; } = new(
        Type,
        "Someone signed in to the console or the CLI",
        "Sent when an account signs in to the console, claims the instance, or a CLI it approved receives its token (via cli), and a new session starts.",
        OrvanoJsonContext.Default.AccountSignedIn);
}

/// <summary>The payload of the <c>cli_login.approved</c> event (spec 0031).</summary>
/// <param name="AccountId">The account that approved the CLI sign in, which the CLI will act as.</param>
/// <param name="ClientName">The client name the CLI sent, such as <c>orvano CLI on mbp</c>.</param>
public sealed record CliLoginApproved(AccountId AccountId, string ClientName)
{
    /// <summary>The event type and audit action: <c>cli_login.approved</c>.</summary>
    public const string Type = "cli_login.approved";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<CliLoginApproved> Definition { get; } = new(
        Type,
        "A CLI sign in was approved",
        "Sent when a person signed in to the console approves a CLI sign in request. The CLI receives its token when it next polls, which sends account.signed_in.",
        OrvanoJsonContext.Default.CliLoginApproved);
}

/// <summary>The payload of the <c>cli_login.denied</c> event (spec 0031).</summary>
/// <param name="AccountId">The account that denied the CLI sign in.</param>
/// <param name="ClientName">The client name the CLI sent.</param>
public sealed record CliLoginDenied(AccountId AccountId, string ClientName)
{
    /// <summary>The event type and audit action: <c>cli_login.denied</c>.</summary>
    public const string Type = "cli_login.denied";

    /// <summary>The event's definition, registered by the Auth module.</summary>
    public static EventDefinition<CliLoginDenied> Definition { get; } = new(
        Type,
        "A CLI sign in was denied",
        "Sent when a person signed in to the console denies a CLI sign in request. The CLI gets auth.cli_login_denied and no token.",
        OrvanoJsonContext.Default.CliLoginDenied);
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
