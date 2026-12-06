using System.ComponentModel.DataAnnotations;
using Orvano.Infrastructure.Secrets;

namespace Orvano.Modules.Auth.PasswordSignIn;

/// <summary>A new user of the project in <c>Orvano-Project</c>, signing up with an email and a password.</summary>
internal sealed class PasswordSignUpRequest
{
    /// <summary>
    /// The user's email: 3 to 254 characters after trimming, exactly one <c>@</c>, no spaces or control characters.
    /// Unique in the project, ignoring case.
    /// </summary>
    [Required]
    public required string Email { get; init; }

    /// <summary>
    /// The password: 8 to 256 characters after Unicode NFKC normalization, not only spaces, no control characters, not
    /// the email, and not in a known data breach.
    /// </summary>
    [Required]
    public required SecretValue Password { get; init; }
}

/// <summary>A user of the project in <c>Orvano-Project</c>, signing in with an email and a password.</summary>
internal sealed class PasswordSignInRequest
{
    /// <summary>The user's email, in any case.</summary>
    [Required]
    public required string Email { get; init; }

    /// <summary>The user's password.</summary>
    [Required]
    public required SecretValue Password { get; init; }
}

/// <summary>A signed in user changing their own password.</summary>
internal sealed class ChangePasswordRequest
{
    /// <summary>The user's current password. A wrong one counts toward the email's sign in lock.</summary>
    [Required]
    public required SecretValue CurrentPassword { get; init; }

    /// <summary>The new password, under the same rules as at sign up. It may equal the current one.</summary>
    [Required]
    public required SecretValue NewPassword { get; init; }
}
