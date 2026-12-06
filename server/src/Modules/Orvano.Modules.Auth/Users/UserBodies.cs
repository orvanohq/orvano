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
}

/// <summary>An end user of a project.</summary>
/// <param name="Id">The user; starts with <c>usr_</c>.</param>
/// <param name="ProjectId">The project the user belongs to.</param>
/// <param name="Email">The email as given (trimmed), or <see langword="null"/> when the user has none.</param>
/// <param name="EmailVerified">Whether the user proved the email, by a verification link or a password reset.</param>
/// <param name="EmailVerifiedAt">When the email was proven, or <see langword="null"/>.</param>
/// <param name="HasPassword">Whether the user has a password to sign in with.</param>
/// <param name="Labels">The user's labels; always empty until user management sets them.</param>
/// <param name="CreatedAt">When the user was created.</param>
/// <param name="UpdatedAt">When the user last changed.</param>
internal sealed record UserBody(UserId Id, ProjectId ProjectId, string? Email, bool EmailVerified, DateTimeOffset? EmailVerifiedAt, bool HasPassword,
    IReadOnlyList<string> Labels, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static UserBody From(User user) => new(user.Id, user.ProjectId, user.Email, user.EmailVerifiedAt is not null, user.EmailVerifiedAt,
        user.PasswordHash is not null, user.Labels, user.CreatedAt, user.UpdatedAt);
}
