using System.Diagnostics.CodeAnalysis;
using Orvano.Modules.Auth.Domain;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Users;

/// <summary>
/// An end user's email (spec 0016, the email rule of spec 0010): trimmed, 3 to 254 characters, exactly one <c>@</c>, no
/// spaces or control characters. <see cref="Normalized"/> (trim, NFKC, lowercase) is unique per project.
/// </summary>
internal sealed record UserEmail(string Value, string Normalized)
{
    public static bool TryCreate(string? text, [NotNullWhen(true)] out UserEmail? email, [NotNullWhen(false)] out string? reason)
    {
        email = null;
        if (!AccountEmail.TryCreate(text, out var parsed, out reason))
        {
            return false;
        }

        email = new UserEmail(parsed.Value, parsed.Normalized);
        return true;
    }
}

/// <summary>
/// A user's Google or Apple account (spec 0022), keyed by the provider's subject. Its email and name are as the
/// provider last gave them, for display: the user's own email never follows them.
/// </summary>
internal sealed record UserIdentity(UserIdentityId Id, ProjectId ProjectId, UserId UserId, string Provider, string Subject, string? Email,
    bool EmailVerified, string? Name, DateTimeOffset CreatedAt, DateTimeOffset LastSignInAt);

/// <summary>
/// A row of <c>auth.users</c> (spec 0016): an end user of one project. Spec 0018 adds the password hash and the
/// verified email. Listing, blocking, deleting and labels are feature 28.
/// </summary>
internal sealed class User
{
    private User()
    {
    }

    public UserId Id { get; private set; }

    /// <summary>The project, by ID only: it lives in the Projects module.</summary>
    public ProjectId ProjectId { get; private set; }

    public string? Email { get; private set; }

    public string? EmailNormalized { get; private set; }

    /// <summary>The user's labels (spec 0027): sorted (ordinal), unique, each a <see cref="UserLabels"/> slug.</summary>
    public List<string> Labels { get; private set; } = [];

    /// <summary>The Argon2id PHC string of the user's password (spec 0018), or <see langword="null"/> when the user has none.</summary>
    public string? PasswordHash { get; private set; }

    /// <summary>When the password was last set; <see langword="null"/> exactly when <see cref="PasswordHash"/> is.</summary>
    public DateTimeOffset? PasswordChangedAt { get; private set; }

    /// <summary>When the email was proven by a link or a reset (spec 0018), or <see langword="null"/>.</summary>
    public DateTimeOffset? EmailVerifiedAt { get; private set; }

    /// <summary>When the user was blocked (spec 0027), or <see langword="null"/> while active.</summary>
    public DateTimeOffset? BlockedAt { get; private set; }

    /// <summary>When a session last started for the user (spec 0027), or <see langword="null"/>.</summary>
    public DateTimeOffset? LastSignInAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>The user's identities (spec 0022), oldest first, as last loaded; empty until loaded.</summary>
    public IReadOnlyList<UserIdentity> Identities { get; private set; } = [];

    /// <summary>Sets the identities the answer shows, read from <c>auth.user_identities</c> in the same transaction.</summary>
    public void UseIdentities(IReadOnlyList<UserIdentity> identities)
    {
        ArgumentNullException.ThrowIfNull(identities);
        Identities = identities;
    }

    /// <summary>Rebuilds a stored user.</summary>
    public static User FromRow(UserId id, ProjectId projectId, string? email, string? emailNormalized, List<string> labels, string? passwordHash,
        DateTimeOffset? passwordChangedAt, DateTimeOffset? emailVerifiedAt, DateTimeOffset? blockedAt, DateTimeOffset? lastSignInAt,
        DateTimeOffset createdAt, DateTimeOffset updatedAt) => new()
        {
            BlockedAt = blockedAt,
            LastSignInAt = lastSignInAt,
            Id = id,
            ProjectId = projectId,
            Email = email,
            EmailNormalized = emailNormalized,
            Labels = labels,
            PasswordHash = passwordHash,
            PasswordChangedAt = passwordChangedAt,
            EmailVerifiedAt = emailVerifiedAt,
            CreatedAt = createdAt,
            UpdatedAt = updatedAt,
        };

    /// <summary>A new user. <paramref name="id"/> is given when the caller needs it first (sign up sets the actor to it).</summary>
    public static User Create(ProjectId projectId, UserEmail? email, DateTimeOffset now, UserId? id = null, string? passwordHash = null,
        IReadOnlyList<string>? labels = null) => new()
        {
            Id = id ?? UserId.New(),
            Labels = labels is null ? [] : [.. labels],
            ProjectId = projectId,
            Email = email?.Value,
            EmailNormalized = email?.Normalized,
            PasswordHash = passwordHash,
            PasswordChangedAt = passwordHash is null ? null : now,
            CreatedAt = now,
            UpdatedAt = now,
        };

    /// <summary>Sets a new password hash (a reset or a change).</summary>
    public void SetPassword(string hash, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(hash);
        if (Email is null)
        {
            // ck_users_password_email: a password needs an email to sign in with.
            throw new InvalidOperationException("A user with no email cannot have a password.");
        }

        PasswordHash = hash;
        PasswordChangedAt = now;
        UpdatedAt = now;
    }

    /// <summary>Whether the user has a password that was set while the email was not yet proven (spec 0021, AC-9).</summary>
    public bool HasUnprovenPassword => PasswordHash is not null && EmailVerifiedAt is null;

    /// <summary>Removes the password (spec 0021: a passwordless sign in proved the inbox of a user whose password was set before).</summary>
    public void ClearPassword(DateTimeOffset now)
    {
        PasswordHash = null;
        PasswordChangedAt = null;
        UpdatedAt = now;
    }

    /// <summary>Marks the email proven, once.</summary>
    public void MarkEmailVerified(DateTimeOffset now)
    {
        EmailVerifiedAt ??= now;
        UpdatedAt = now;
    }

    /// <summary>Whether the user is blocked (spec 0027).</summary>
    public bool Blocked => BlockedAt is not null;

    /// <summary>Replaces the labels with a set <see cref="UserLabels.TryNormalize"/> made; answers whether they changed.</summary>
    public bool ReplaceLabels(IReadOnlyList<string> labels, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(labels);
        if (Labels.SequenceEqual(labels, StringComparer.Ordinal))
        {
            return false;
        }

        Labels = [.. labels];
        UpdatedAt = now;
        return true;
    }

    /// <summary>
    /// Changes the email (spec 0027, AC-5), or removes it with <see langword="null"/>; answers whether it changed. A real
    /// change clears the verified time; the caller sets it again when the same request says so.
    /// </summary>
    public bool ChangeEmail(UserEmail? email, DateTimeOffset now)
    {
        if (string.Equals(EmailNormalized, email?.Normalized, StringComparison.Ordinal))
        {
            // The same address written another way (its case, say): shown as given, still the proven address.
            if (string.Equals(Email, email?.Value, StringComparison.Ordinal))
            {
                return false;
            }

            Email = email?.Value;
            UpdatedAt = now;
            return true;
        }

        Email = email?.Value;
        EmailNormalized = email?.Normalized;
        EmailVerifiedAt = null;
        UpdatedAt = now;
        return true;
    }

    /// <summary>Marks the email proven or not (spec 0027, an admin's call); answers whether it changed.</summary>
    public bool SetEmailVerified(bool verified, DateTimeOffset now)
    {
        if (verified == EmailVerifiedAt is not null)
        {
            return false;
        }

        EmailVerifiedAt = verified ? now : null;
        UpdatedAt = now;
        return true;
    }

    /// <summary>Blocks or unblocks the user (spec 0027, AC-7); answers whether it changed.</summary>
    public bool SetBlocked(bool blocked, DateTimeOffset now)
    {
        if (blocked == Blocked)
        {
            return false;
        }

        BlockedAt = blocked ? now : null;
        UpdatedAt = now;
        return true;
    }

    /// <summary>Records a session start (spec 0027, AC-15). <see cref="UpdatedAt"/> does not move.</summary>
    public void SignedIn(DateTimeOffset now) => LastSignInAt = now;
}
