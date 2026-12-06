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
