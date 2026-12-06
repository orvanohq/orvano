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

    /// <summary>
    /// Optional. The page of your app a verification email's link opens, on the origin of one of the project's web
    /// platforms. When set, the user is also sent that email; SMTP must be set up.
    /// </summary>
    public string? RedirectUrl { get; init; }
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

/// <summary>Someone asking for a password reset email.</summary>
internal sealed class PasswordRecoveryRequest
{
    /// <summary>The user's email, in any case. The answer is the same whether or not a user has it.</summary>
    [Required]
    public required string Email { get; init; }

    /// <summary>
    /// The page of your app the emailed link opens: an absolute <c>http</c> or <c>https</c> URL on the origin of one of
    /// the project's web platforms. The link adds <c>orvano_token</c> and <c>orvano_action=reset_password</c> to its query.
    /// </summary>
    [Required]
    public required string RedirectUrl { get; init; }
}

/// <summary>A new password set from a reset link.</summary>
internal sealed class PasswordResetRequest
{
    /// <summary>The <c>orvano_token</c> from the reset link.</summary>
    [Required]
    public required string Token { get; init; }

    /// <summary>The new password, under the same rules as at sign up.</summary>
    [Required]
    public required SecretValue Password { get; init; }
}

/// <summary>A signed in user asking for a new verification email.</summary>
internal sealed class SendEmailVerificationRequest
{
    /// <summary>
    /// The page of your app the emailed link opens, on the origin of one of the project's web platforms. The link adds
    /// <c>orvano_token</c> and <c>orvano_action=verify_email</c> to its query.
    /// </summary>
    [Required]
    public required string RedirectUrl { get; init; }
}

/// <summary>The token from a verification link.</summary>
internal sealed class VerifyEmailRequest
{
    /// <summary>The <c>orvano_token</c> from the verification link.</summary>
    [Required]
    public required string Token { get; init; }
}
