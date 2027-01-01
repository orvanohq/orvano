using System.Text;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Auth.Domain;

namespace Orvano.Modules.Auth.Passwords;

/// <summary>Why a new password is refused: the field error code (<c>too_short</c>, <c>too_long</c>, <c>invalid</c> or <c>breached</c>) and a reason that never repeats the password.</summary>
internal sealed record PasswordRefusal(string Code, string Reason);

/// <summary>
/// The rules for every new password (spec 0010 AC-5, spec 0018 AC-2): <c>minLength</c> to 256 Unicode scalars (code
/// points) after NFKC normalization, never trimmed or cut; not only white space; no control
/// character and nothing without a normal form (<see cref="NormalForm"/>); and not equal
/// to the email, both trimmed, ignoring case. Console accounts need 12, end users 8. No outside call: the breach check
/// runs in <see cref="PasswordPolicy"/>.
/// </summary>
internal static class PasswordRules
{
    public const int ConsoleMinLength = 12;
    public const int EndUserMinLength = 8;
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

    /// <summary>Whether a hash of the typed password can exist: it is not oversized and it has a normal form.</summary>
    public static bool CanBeHashed(SecretValue password) => !IsOversized(password) && NormalForm.Exists(password.Reveal());

    /// <summary>The form every password is hashed and checked in. Only for one that <see cref="CanBeHashed"/>.</summary>
    public static string Normalize(SecretValue password)
    {
        ArgumentNullException.ThrowIfNull(password);
        return password.Reveal().Normalize(NormalizationForm.FormKC);
    }

    /// <summary>Why the password breaks a rule, or <see langword="null"/> when it keeps them all.</summary>
    /// <param name="password">The new password as typed.</param>
    /// <param name="email">The email it must not equal, or <see langword="null"/> when there is none to compare.</param>
    /// <param name="minLength"><see cref="ConsoleMinLength"/> or <see cref="EndUserMinLength"/>.</param>
    public static PasswordRefusal? Evaluate(SecretValue password, string? email, int minLength)
    {
        if (IsOversized(password))
        {
            return TooLong();
        }

        if (!CanBeHashed(password))
        {
            return new PasswordRefusal("invalid", "A password holds only valid characters.");
        }

        var normalized = Normalize(password);
        var length = 0;
        var blank = true;
        foreach (var rune in normalized.EnumerateRunes())
        {
            length++;
            if (Rune.IsControl(rune))
            {
                return new PasswordRefusal("invalid", "A password must not hold a control character, such as a tab or a line break.");
            }

            blank &= Rune.IsWhiteSpace(rune);
        }

        if (length < minLength)
        {
            return new PasswordRefusal("too_short", $"A password is at least {minLength} characters.");
        }

        if (length > MaxLength)
        {
            return TooLong();
        }

        if (blank)
        {
            return new PasswordRefusal("invalid", "A password must not be only spaces.");
        }

        return email is not null && string.Equals(normalized.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase)
            ? new PasswordRefusal("invalid", "A password must not be the account's email.")
            : null;
    }

    private static PasswordRefusal TooLong() => new("too_long", $"A password is at most {MaxLength} characters.");
}
