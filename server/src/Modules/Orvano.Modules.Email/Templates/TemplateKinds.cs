using Orvano.Contracts;

namespace Orvano.Modules.Email.Templates;

/// <summary>The wire names of the four auth emails, in their list order (spec 0017, AC-7).</summary>
internal static class TemplateKinds
{
    public static readonly IReadOnlyList<AuthEmailKind> All =
        [AuthEmailKind.Verification, AuthEmailKind.MagicLink, AuthEmailKind.Passcode, AuthEmailKind.PasswordReset];

    public static string ToName(this AuthEmailKind kind) => kind switch
    {
        AuthEmailKind.Verification => "verification",
        AuthEmailKind.MagicLink => "magic_link",
        AuthEmailKind.Passcode => "passcode",
        AuthEmailKind.PasswordReset => "password_reset",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not an auth email kind."),
    };

    public static bool TryParse(string? name, out AuthEmailKind kind)
    {
        foreach (var candidate in All)
        {
            if (string.Equals(candidate.ToName(), name, StringComparison.Ordinal))
            {
                kind = candidate;
                return true;
            }
        }

        kind = default;
        return false;
    }

    public static AuthEmailKind FromName(string name) =>
        TryParse(name, out var kind) ? kind : throw new FormatException($"'{name}' is not an auth email kind.");
}
