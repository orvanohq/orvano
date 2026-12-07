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

    /// <summary>Always empty in this feature (feature 28 sets labels).</summary>
    public List<string> Labels { get; private set; } = [];

    /// <summary>The Argon2id PHC string of the user's password (spec 0018), or <see langword="null"/> when the user has none.</summary>
    public string? PasswordHash { get; private set; }

    /// <summary>When the password was last set; <see langword="null"/> exactly when <see cref="PasswordHash"/> is.</summary>
    public DateTimeOffset? PasswordChangedAt { get; private set; }

    /// <summary>When the email was proven by a link or a reset (spec 0018), or <see langword="null"/>.</summary>
    public DateTimeOffset? EmailVerifiedAt { get; private set; }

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
        DateTimeOffset? passwordChangedAt, DateTimeOffset? emailVerifiedAt, DateTimeOffset createdAt, DateTimeOffset updatedAt) => new()
        {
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
    public static User Create(ProjectId projectId, UserEmail? email, DateTimeOffset now, UserId? id = null, string? passwordHash = null) => new()
    {
        Id = id ?? UserId.New(),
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
}
