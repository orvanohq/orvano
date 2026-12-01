using System.Text;
using Orvano.Infrastructure.Secrets;

namespace Orvano.Modules.Auth.Passwords;

/// <summary>
/// The rules for a new console password (spec 0010, AC-5): 12 to 256 characters after Unicode NFKC normalization, and
/// not equal to the account's email, ignoring case. No outside call: the breach check waits for feature 20.
/// </summary>
internal static class PasswordRules
{
    public const int MinLength = 12;
    public const int MaxLength = 256;

    /// <summary>
    /// Past this many characters as typed, a password is never normalized or hashed: NFKC cannot shrink it back under
    /// <see cref="MaxLength"/>, so it is too long for a rule check and can never match a stored hash.
    /// </summary>
    public const int MaxTypedLength = MaxLength * 4;

    /// <summary>Whether the typed password is longer than any password could be.</summary>
    public static bool IsOversized(SecretValue password)
    {
        ArgumentNullException.ThrowIfNull(password);
        return password.Reveal().Length > MaxTypedLength;
    }

    /// <summary>The form every password is hashed and checked in.</summary>
    public static string Normalize(SecretValue password)
    {
        ArgumentNullException.ThrowIfNull(password);
        return password.Reveal().Normalize(NormalizationForm.FormKC);
    }

    /// <summary>Why the password breaks a rule, or <see langword="null"/> when it keeps them all. Never repeats the password.</summary>
    public static string? Check(SecretValue password, string email)
    {
        ArgumentNullException.ThrowIfNull(email);
        if (IsOversized(password))
        {
            return $"A password is at most {MaxLength} characters.";
        }

        var normalized = Normalize(password);
        var length = normalized.EnumerateRunes().Count();
        if (length < MinLength)
        {
            return $"A password is at least {MinLength} characters.";
        }

        if (length > MaxLength)
        {
            return $"A password is at most {MaxLength} characters.";
        }

        return string.Equals(normalized.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase)
            ? "A password must not be the account's email."
            : null;
    }

    /// <summary>The field error code for <see cref="Check"/>'s reason.</summary>
    public static string CodeFor(SecretValue password)
    {
        if (IsOversized(password))
        {
            return "too_long";
        }

        var length = Normalize(password).EnumerateRunes().Count();
        return length < MinLength ? "too_short" : length > MaxLength ? "too_long" : "invalid";
    }
}
