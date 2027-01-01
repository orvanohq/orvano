using System.Diagnostics.CodeAnalysis;
using System.Net;
using Orvano.Infrastructure.Api.Access;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Domain;

/// <summary>
/// A console email address (spec 0010, "Email rule"): trimmed, 3 to 254 characters, exactly one <c>@</c>, no spaces
/// or control characters. <see cref="Normalized"/> (trim, NFKC, lowercase) is the unique key, the lookup key and the
/// throttle key; <see cref="Value"/> is kept as typed, for display.
/// </summary>
internal sealed record AccountEmail
{
    private AccountEmail(string value, string normalized)
    {
        Value = value;
        Normalized = normalized;
    }

    public string Value { get; }

    public string Normalized { get; }

    /// <summary>The normalized form of any text, valid or not: the throttle key of a sign in attempt.</summary>
    public static string Normalize(string? text) => NormalForm.OfAny((text ?? "").Trim()).ToLowerInvariant();

    public static bool TryCreate(string? text, [NotNullWhen(true)] out AccountEmail? email, [NotNullWhen(false)] out string? reason)
    {
        email = null;
        var trimmed = (text ?? "").Trim();
        reason = trimmed.Length is < 3 or > 254 ? "An email is 3 to 254 characters."
            : trimmed.Count(c => c == '@') != 1 || trimmed.StartsWith('@') || trimmed.EndsWith('@') ? "An email has exactly one @ with text on both sides."
            : trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ? "An email has no spaces or control characters."
            : !NormalForm.Exists(trimmed) ? "An email holds only valid characters."
            : null;
        if (reason is not null)
        {
            return false;
        }

        email = new AccountEmail(trimmed, Normalize(trimmed));
        return true;
    }

    /// <summary>Rebuilds a stored email.</summary>
    public static AccountEmail FromDatabase(string value, string normalized) => new(value, normalized);
}

/// <summary>A person's name on a console account: 1 to 100 characters after trimming, no control characters.</summary>
internal static class AccountName
{
    public const int MaxLength = 100;

    public static bool TryCreate(string? text, [NotNullWhen(true)] out string? name, [NotNullWhen(false)] out string? reason)
    {
        var trimmed = (text ?? "").Trim();
        var length = trimmed.EnumerateRunes().Count();
        reason = length is 0 or > MaxLength ? $"A name is 1 to {MaxLength} characters."
            : trimmed.Any(char.IsControl) ? "A name has no control characters."
            : null;
        name = reason is null ? trimmed : null;
        return reason is null;
    }
}

/// <summary>A console account (spec 0010, "Data model"). Its password is only ever held as an Argon2id PHC string.</summary>
internal sealed class Account
{
    private Account(AccountId id, string email, string emailNormalized, string name, string passwordHash, string? pendingRole, DateTimeOffset createdAt)
    {
        PendingRole = pendingRole;
        Id = id;
        Email = email;
        EmailNormalized = emailNormalized;
        Name = name;
        PasswordHash = passwordHash;
        PasswordChangedAt = createdAt;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public AccountId Id { get; private set; }

    public string Email { get; private set; }

    public string EmailNormalized { get; private set; }

    public string Name { get; private set; }

    public string PasswordHash { get; private set; }

    public DateTimeOffset PasswordChangedAt { get; private set; }

    /// <summary>
    /// The role the account waits to join with (spec 0011): set by the claim (<c>admin</c>) and by an accepted
    /// invitation, cleared when its member exists. A removed account never has one, so nothing can add it back.
    /// </summary>
    public string? PendingRole { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>A new account that waits to join the organization with <paramref name="pendingRole"/>.</summary>
    public static Account Create(AccountEmail email, string name, string passwordHash, ApiRole pendingRole, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(email);
        return new Account(AccountId.New(), email.Value, email.Normalized, name, passwordHash, pendingRole.ToName(), now);
    }

    public void Rename(string name, DateTimeOffset now)
    {
        Name = name;
        UpdatedAt = now;
    }

    /// <summary>A new password chosen by its owner or reset on the server.</summary>
    public void SetPassword(string passwordHash, DateTimeOffset now)
    {
        PasswordHash = passwordHash;
        PasswordChangedAt = now;
        UpdatedAt = now;
    }

    /// <summary>The same password hashed with the current settings. Not a password change: its time stays.</summary>
    public void UpgradeHash(string passwordHash) => PasswordHash = passwordHash;
}

/// <summary>The kinds of <see cref="AccountSession"/> (spec 0031): a console session or a CLI login.</summary>
internal static class AccountSessionKinds
{
    public const string Console = "console";
    public const string Cli = "cli";
}

/// <summary>
/// One console session (spec 0010) or CLI login (spec 0031). The database holds only the SHA-256 of its token. It lives
/// until <see cref="ExpiresAt"/>, and until <see cref="LastSeenAt"/> plus its kind's idle timeout.
/// </summary>
internal sealed class AccountSession
{
    private AccountSession(AccountSessionId id, AccountId accountId, byte[] tokenHash, DateTimeOffset createdAt, DateTimeOffset expiresAt, IPAddress? ip, string? userAgent, string kind, string? clientName)
    {
        Kind = kind;
        ClientName = clientName;
        Id = id;
        AccountId = accountId;
        TokenHash = tokenHash;
        CreatedAt = createdAt;
        LastSeenAt = createdAt;
        ExpiresAt = expiresAt;
        Ip = ip;
        UserAgent = userAgent;
    }

    public const int MaxUserAgentLength = 512;

    public AccountSessionId Id { get; private set; }

    public AccountId AccountId { get; private set; }

    public byte[] TokenHash { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset LastSeenAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    public IPAddress? Ip { get; private set; }

    public string? UserAgent { get; private set; }

    /// <summary><see cref="AccountSessionKinds.Console"/> or <see cref="AccountSessionKinds.Cli"/>.</summary>
    public string Kind { get; private set; }

    /// <summary>The CLI's client name; <see langword="null"/> for a console session.</summary>
    public string? ClientName { get; private set; }

    public static AccountSession Start(AccountId accountId, byte[] tokenHash, DateTimeOffset now, TimeSpan lifetime, IPAddress? ip, string? userAgent) =>
        new(AccountSessionId.New(), accountId, tokenHash, now, now + lifetime, ip, Cut(userAgent), AccountSessionKinds.Console, null);

    /// <summary>A CLI login (spec 0031): an <c>orl_</c> token's session, approved in the console.</summary>
    public static AccountSession StartCli(AccountId accountId, byte[] tokenHash, DateTimeOffset now, TimeSpan lifetime, IPAddress? ip, string? userAgent, string clientName) =>
        new(AccountSessionId.New(), accountId, tokenHash, now, now + lifetime, ip, Cut(userAgent), AccountSessionKinds.Cli, clientName);

    private static string? Cut(string? userAgent) => userAgent is { Length: > MaxUserAgentLength } ? userAgent[..MaxUserAgentLength] : userAgent;
}

/// <summary>The one row that marks the instance as claimed (spec 0010, "Claim record"). Written once, never changed.</summary>
internal sealed class InstanceClaimRow
{
    public const short OnlyId = 1;

    public short Id { get; set; } = OnlyId;

    /// <summary>The claimant, or <see langword="null"/> once they were removed and their account deleted (spec 0011).</summary>
    public AccountId? AccountId { get; set; }

    public required string OrganizationName { get; set; }

    public DateTimeOffset ClaimedAt { get; set; }
}

/// <summary>The sign in throttle's counter for one email (spec 0010, "Sign in"). Written only by raw SQL.</summary>
internal sealed class SignInFailureRow
{
    public required string EmailKey { get; set; }

    public int Failures { get; set; }

    public DateTimeOffset WindowStartedAt { get; set; }

    public DateTimeOffset? LockedUntil { get; set; }
}
