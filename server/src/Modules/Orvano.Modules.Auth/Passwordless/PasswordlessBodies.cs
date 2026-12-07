using System.ComponentModel.DataAnnotations;

namespace Orvano.Modules.Auth.Passwordless;

/// <summary>Someone asking for a sign in link for an email, in the project in <c>Orvano-Project</c>.</summary>
internal sealed class SendMagicLinkRequest
{
    /// <summary>The email to send the link to: 3 to 254 characters after trimming, exactly one <c>@</c>, no spaces or control characters.</summary>
    [Required]
    public required string Email { get; init; }

    /// <summary>
    /// The page of your app the link opens, on the origin of one of the project's web platforms. The link adds
    /// <c>orvano_token</c> and <c>orvano_action=magic_link</c> to its query.
    /// </summary>
    [Required]
    public required string RedirectUrl { get; init; }

    /// <summary>
    /// Optional, <see langword="true"/> when absent. Whether using the link may create a user when no user of the
    /// project has the email. With <see langword="false"/>, an unknown email gets the same answer and no email.
    /// </summary>
    public bool? CreateUser { get; init; }
}

/// <summary>The token from a magic link.</summary>
internal sealed class MagicLinkSignInRequest
{
    /// <summary>The <c>orvano_token</c> from the link.</summary>
    [Required]
    public required string Token { get; init; }
}

/// <summary>Someone asking for a six digit sign in code by email, in the project in <c>Orvano-Project</c>.</summary>
internal sealed class SendPasscodeRequest
{
    /// <summary>The email to send the code to: 3 to 254 characters after trimming, exactly one <c>@</c>, no spaces or control characters.</summary>
    [Required]
    public required string Email { get; init; }

    /// <summary>
    /// Optional, <see langword="true"/> when absent. Whether using the code may create a user when no user of the
    /// project has the email. With <see langword="false"/>, an unknown email gets the same answer and no email.
    /// </summary>
    public bool? CreateUser { get; init; }
}

/// <summary>An email and the code that was sent to it.</summary>
internal sealed class PasscodeSignInRequest
{
    /// <summary>The email the code was sent to, in any case.</summary>
    [Required]
    public required string Email { get; init; }

    /// <summary>The six digit code. Spaces and hyphens inside it are ignored.</summary>
    [Required]
    public required string Code { get; init; }
}
