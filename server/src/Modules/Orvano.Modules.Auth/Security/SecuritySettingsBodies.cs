using System.ComponentModel.DataAnnotations;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Api.Validation;

namespace Orvano.Modules.Auth.Security;

/// <summary>
/// A project's auth security settings (spec 0026, AC-1): the seven limits, the failed sign in lock and the password
/// rules, each with whether it is the instance default.
/// </summary>
/// <param name="Limits">The seven auth limits.</param>
/// <param name="SignInLock">The failed password sign in lock per email.</param>
/// <param name="PasswordMinLength">The shortest new end user password.</param>
/// <param name="BreachedPasswordCheck">Whether a new end user password is checked against known breaches.</param>
/// <param name="UpdatedAt">When the settings last changed; <see langword="null"/> until the first change.</param>
internal sealed record SecuritySettingsBody(
    SecurityLimitsBody Limits,
    SignInLockBody SignInLock,
    PasswordMinLengthBody PasswordMinLength,
    BreachedPasswordCheckBody BreachedPasswordCheck,
    DateTimeOffset? UpdatedAt)
{
    public static SecuritySettingsBody From(SecuritySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        LimitBody Limit(string name) => LimitBody.From(settings.Limits[name]);
        return new SecuritySettingsBody(
            new SecurityLimitsBody(
                Limit(AuthLimitNames.SignInPerIp),
                Limit(AuthLimitNames.SignUpPerIp),
                Limit(AuthLimitNames.SignUpPerEmail),
                Limit(AuthLimitNames.EmailPerIp),
                Limit(AuthLimitNames.EmailPerEmail),
                Limit(AuthLimitNames.PasscodePerEmail),
                Limit(AuthLimitNames.OAuthStartPerIp)),
            new SignInLockBody(settings.SignInLock.Max, settings.SignInLock.WindowSeconds, settings.SignInLock.IsDefault),
            new PasswordMinLengthBody(settings.PasswordMinLength, settings.PasswordMinLengthIsDefault),
            new BreachedPasswordCheckBody(settings.BreachedPasswordCheck, settings.BreachedPasswordCheckIsDefault, settings.BreachedPasswordCheckAvailable),
            settings.UpdatedAt);
    }
}

/// <summary>The seven auth limits of a project (spec 0026, "Limits and defaults").</summary>
/// <param name="SignInPerIp">Password, magic link, passcode, password reset and Google or Apple code sign ins, per address.</param>
/// <param name="SignUpPerIp">Password sign ups, per address.</param>
/// <param name="SignUpPerEmail">Password sign ups, per email.</param>
/// <param name="EmailPerIp">Magic link, passcode, verification and password reset emails, per address.</param>
/// <param name="EmailPerEmail">The same emails, per email.</param>
/// <param name="PasscodePerEmail">Passcode sign ins, per email.</param>
/// <param name="OAuthStartPerIp">Google and Apple sign ins started, per address.</param>
internal sealed record SecurityLimitsBody(
    LimitBody SignInPerIp,
    LimitBody SignUpPerIp,
    LimitBody SignUpPerEmail,
    LimitBody EmailPerIp,
    LimitBody EmailPerEmail,
    LimitBody PasscodePerEmail,
    [property: System.Text.Json.Serialization.JsonPropertyName("oauth_start_per_ip")] LimitBody OAuthStartPerIp);

/// <summary>One auth limit: at most <paramref name="Max"/> requests per <paramref name="WindowSeconds"/>.</summary>
/// <param name="Max">The requests allowed per window, 1 to 10,000.</param>
/// <param name="WindowSeconds">The window: 60, 300, 900, 3600, 21600 or 86400 seconds.</param>
/// <param name="IsDefault">Whether this is the instance default (the project never overrode it).</param>
internal sealed record LimitBody(int Max, int WindowSeconds, bool IsDefault)
{
    public static LimitBody From(LimitValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new LimitBody(value.Max, value.WindowSeconds, value.IsDefault);
    }
}

/// <summary>The failed sign in lock: an email is locked after <paramref name="MaxFailures"/> wrong passwords within the window.</summary>
/// <param name="MaxFailures">Wrong passwords that lock the email, 1 to 100.</param>
/// <param name="WindowSeconds">The window, and how long the lock lasts: 60, 300, 900, 3600, 21600 or 86400 seconds.</param>
/// <param name="IsDefault">Whether this is the instance default.</param>
internal sealed record SignInLockBody(int MaxFailures, int WindowSeconds, bool IsDefault);

/// <summary>The shortest new end user password.</summary>
/// <param name="Value">8 to 64 characters.</param>
/// <param name="IsDefault">Whether this is the default, 8.</param>
internal sealed record PasswordMinLengthBody(int Value, bool IsDefault);

/// <summary>The breached password check of new end user passwords.</summary>
/// <param name="Value">Whether the project wants the check.</param>
/// <param name="IsDefault">Whether this is the default, on.</param>
/// <param name="Available">Whether the instance runs the check at all (<c>Auth:BreachedPasswords:Enabled</c>); when not, no password is checked whatever the value.</param>
internal sealed record BreachedPasswordCheckBody(bool Value, bool IsDefault, bool Available);

/// <summary>
/// The body of <c>security_settings.update</c> (spec 0026, AC-2): only the settings sent change; <c>null</c> resets one to
/// the instance default.
/// </summary>
internal sealed class UpdateSecuritySettingsRequest
{
    /// <summary>The limits to change, by name; <c>null</c> resets all seven.</summary>
    public Optional<UpdateSecurityLimits?> Limits { get; init; }

    /// <summary>The failed sign in lock; <c>null</c> resets it.</summary>
    public Optional<SignInLockInput?> SignInLock { get; init; }

    /// <summary>The shortest new end user password, 8 to 64; <c>null</c> resets it to 8.</summary>
    [Range(SecurityRules.MinPasswordLength, SecurityRules.MaxPasswordLength)]
    public Optional<int?> PasswordMinLength { get; init; }

    /// <summary>Whether new end user passwords are checked against known breaches; <c>null</c> resets it to on.</summary>
    public Optional<bool?> BreachedPasswordCheck { get; init; }
}

/// <summary>The limits to change. Each one sent is set; <c>null</c> resets it to the instance default.</summary>
internal sealed class UpdateSecurityLimits
{
    public Optional<LimitInput?> SignInPerIp { get; init; }

    public Optional<LimitInput?> SignUpPerIp { get; init; }

    public Optional<LimitInput?> SignUpPerEmail { get; init; }

    public Optional<LimitInput?> EmailPerIp { get; init; }

    public Optional<LimitInput?> EmailPerEmail { get; init; }

    public Optional<LimitInput?> PasscodePerEmail { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("oauth_start_per_ip")]
    public Optional<LimitInput?> OAuthStartPerIp { get; init; }

    /// <summary>Each limit by its API name.</summary>
    public IEnumerable<(string Name, Optional<LimitInput?> Value)> Named() =>
    [
        (AuthLimitNames.SignInPerIp, SignInPerIp),
        (AuthLimitNames.SignUpPerIp, SignUpPerIp),
        (AuthLimitNames.SignUpPerEmail, SignUpPerEmail),
        (AuthLimitNames.EmailPerIp, EmailPerIp),
        (AuthLimitNames.EmailPerEmail, EmailPerEmail),
        (AuthLimitNames.PasscodePerEmail, PasscodePerEmail),
        (AuthLimitNames.OAuthStartPerIp, OAuthStartPerIp),
    ];
}

/// <summary>A limit to set: both fields are required.</summary>
internal sealed class LimitInput : IValidatableObject
{
    /// <summary>The requests allowed per window, 1 to 10,000.</summary>
    [Required]
    [Range(SecurityRules.MinLimit, SecurityRules.MaxLimit)]
    public int? Max { get; init; }

    /// <summary>The window: 60, 300, 900, 3600, 21600 or 86400 seconds.</summary>
    [Required]
    public int? WindowSeconds { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext) => WindowRule.Check(WindowSeconds, nameof(WindowSeconds));
}

/// <summary>The failed sign in lock to set: both fields are required.</summary>
internal sealed class SignInLockInput : IValidatableObject
{
    /// <summary>Wrong passwords that lock the email, 1 to 100.</summary>
    [Required]
    [Range(SecurityRules.MinLockFailures, SecurityRules.MaxLockFailures)]
    public int? MaxFailures { get; init; }

    /// <summary>The window and the lock's length: 60, 300, 900, 3600, 21600 or 86400 seconds.</summary>
    [Required]
    public int? WindowSeconds { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext) => WindowRule.Check(WindowSeconds, nameof(WindowSeconds));
}

internal static class WindowRule
{
    public static IEnumerable<ValidationResult> Check(int? seconds, string member)
    {
        if (seconds is { } value && !SecurityRules.IsWindowSeconds(value))
        {
            yield return new FieldValidationResult("invalid_value", "Must be one of 60, 300, 900, 3600, 21600 or 86400 seconds.", member);
        }
    }
}
