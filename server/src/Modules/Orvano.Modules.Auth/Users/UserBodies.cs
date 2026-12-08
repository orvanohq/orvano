using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Users;

/// <summary>A user to create in the project in <c>Orvano-Project</c>.</summary>
internal sealed class CreateUserRequest
{
    /// <summary>
    /// The user's email, or leave it out for a user with none: 3 to 254 characters after trimming, exactly one <c>@</c>,
    /// no spaces or control characters. Unique in the project, ignoring case.
    /// </summary>
    public string? Email { get; init; }

    /// <summary>
    /// The user's labels (spec 0027), or leave it out for none: at most 20 different ones, each 1 to 36 characters of
    /// lowercase letters, digits, <c>_</c> and <c>-</c>, starting with a letter or digit. Stored sorted, without duplicates.
    /// </summary>
    public IReadOnlyList<string?>? Labels { get; init; }
}

/// <summary>
/// A change to a user (spec 0027): send only the fields to change. Setting or clearing the password, or blocking the
/// user, ends every session they have.
/// </summary>
internal sealed class UpdateUserRequest
{
    /// <summary>
    /// The new email, or <c>null</c> to remove it (refused while the user has a password). A new email is unverified
    /// unless <c>email_verified: true</c> comes with it. Unique in the project, ignoring case.
    /// </summary>
    public Optional<string?> Email { get; init; }

    /// <summary>Whether the email is proven: <c>true</c> marks it verified now, <c>false</c> clears it. Needs an email.</summary>
    public Optional<bool?> EmailVerified { get; init; }

    /// <summary>
    /// A new password, checked by the project's password rules, or <c>null</c> to remove it. Needs an email. Either ends
    /// every session of the user.
    /// </summary>
    public Optional<SecretValue?> Password { get; init; }

    /// <summary>The whole new set of labels (replaces the old one): at most 20, each a lowercase slug. <c>[]</c> removes them all.</summary>
    public Optional<IReadOnlyList<string?>> Labels { get; init; }

    /// <summary><c>true</c> blocks the user: every session ends and no sign in works until <c>false</c> unblocks them.</summary>
    public Optional<bool?> Blocked { get; init; }
}

/// <summary>An end user of a project.</summary>
/// <param name="Id">The user; starts with <c>usr_</c>.</param>
/// <param name="ProjectId">The project the user belongs to.</param>
/// <param name="Email">The email as given (trimmed), or <see langword="null"/> when the user has none.</param>
/// <param name="EmailVerified">Whether the user proved the email, by a verification link or a password reset.</param>
/// <param name="EmailVerifiedAt">When the email was proven, or <see langword="null"/>.</param>
/// <param name="HasPassword">Whether the user has a password to sign in with.</param>
/// <param name="Labels">The user's labels, sorted; empty when none.</param>
/// <param name="CreatedAt">When the user was created.</param>
/// <param name="UpdatedAt">When the user last changed.</param>
/// <param name="Identities">The Google and Apple accounts the user signs in with, oldest first; empty when none.</param>
/// <param name="Blocked">Whether the user is blocked: no sign in works for them.</param>
/// <param name="BlockedAt">When the user was blocked, or <see langword="null"/>.</param>
/// <param name="LastSignInAt">When a session last started for the user, or <see langword="null"/>.</param>
/// <param name="PasswordChangedAt">When the password was last set, or <see langword="null"/> when the user has none.</param>
internal sealed record UserBody(UserId Id, ProjectId ProjectId, string? Email, bool EmailVerified, DateTimeOffset? EmailVerifiedAt, bool HasPassword,
    IReadOnlyList<string> Labels, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, IReadOnlyList<UserIdentityBody> Identities,
    bool Blocked, DateTimeOffset? BlockedAt, DateTimeOffset? LastSignInAt, DateTimeOffset? PasswordChangedAt)
{
    public static UserBody From(User user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new(user.Id, user.ProjectId, user.Email, user.EmailVerifiedAt is not null, user.EmailVerifiedAt,
            user.PasswordHash is not null, user.Labels, user.CreatedAt, user.UpdatedAt, [.. user.Identities.Select(UserIdentityBody.From)],
            user.Blocked, user.BlockedAt, user.LastSignInAt, user.PasswordChangedAt);
    }
}

/// <summary>A Google or Apple account a user signs in with (spec 0022). Never the provider's own ID for the person.</summary>
/// <param name="Id">The identity; starts with <c>idn_</c>.</param>
/// <param name="Provider"><c>google</c> or <c>apple</c>.</param>
/// <param name="Email">The email the provider last gave, or <see langword="null"/>. It may differ from the user's own email (an Apple private relay address, say).</param>
/// <param name="Name">The person's name as the provider gave it, or <see langword="null"/>. Apple sends it only on the first sign in.</param>
/// <param name="CreatedAt">When the account was linked.</param>
/// <param name="LastSignInAt">When the user last signed in with it.</param>
internal sealed record UserIdentityBody(UserIdentityId Id, string Provider, string? Email, string? Name, DateTimeOffset CreatedAt, DateTimeOffset LastSignInAt)
{
    public static UserIdentityBody From(UserIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return new(identity.Id, identity.Provider, identity.Email, identity.Name, identity.CreatedAt, identity.LastSignInAt);
    }
}
