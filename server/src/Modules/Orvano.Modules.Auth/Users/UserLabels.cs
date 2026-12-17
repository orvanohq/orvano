using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Auth.Users;

/// <summary>
/// The label format of spec 0027 (AC-4): 1 to 36 characters, a lowercase letter or digit first, then lowercase letters,
/// digits, <c>_</c> and <c>-</c>. A user holds at most 20, stored sorted (ordinal) and unique. Nothing is lowered
/// silently: <c>Pro</c> is refused, not turned into <c>pro</c>.
/// </summary>
internal static partial class UserLabels
{
    /// <summary>
    /// Spec 0097, SR-25: an agent token without <c>admin</c> may remove a user's labels but never add one. A label is a
    /// principal in table and bucket rules, so adding one to a user whose email the agent chose would give a person
    /// rule privileges the token's own scopes never held, for as long as that person's session lives.
    /// </summary>
    public static ProblemResult AgentMayNotAdd() =>
        AccessErrors.AgentApprovalRequired.Problem(
            "Giving a user a label gives them what the project's rules give that label, and this agent token does not hold the admin scope. It may remove labels; a person adds them.");

    /// <summary>The most labels one user holds.</summary>
    public const int MaxPerUser = 20;

    /// <summary>The longest label.</summary>
    public const int MaxLength = 36;

    /// <summary>Whether <paramref name="label"/> is one label in the format.</summary>
    public static bool IsValid(string? label) => label is not null && Pattern().IsMatch(label);

    /// <summary>
    /// The labels as stored: deduplicated and sorted, or the field error on <paramref name="field"/> (<c>invalid_label</c>
    /// naming the first bad entry, or <c>too_many_labels</c>).
    /// </summary>
    public static bool TryNormalize(IReadOnlyList<string?> labels, string field, [NotNullWhen(true)] out IReadOnlyList<string>? normalized,
        [NotNullWhen(false)] out FieldError? error)
    {
        ArgumentNullException.ThrowIfNull(labels);
        normalized = null;
        error = null;
        for (var index = 0; index < labels.Count; index++)
        {
            if (!IsValid(labels[index]))
            {
                var shown = labels[index] is { } text ? $"'{text}'" : "null";
                error = new FieldError("body", field, "invalid_label", string.Create(CultureInfo.InvariantCulture,
                    $"The label at index {index} ({shown}) is not a label: 1 to {MaxLength} characters, lowercase letters, digits, '_' and '-', starting with a letter or digit."));
                return false;
            }
        }

        var set = labels.OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (set.Count > MaxPerUser)
        {
            error = new FieldError("body", field, "too_many_labels", string.Create(CultureInfo.InvariantCulture,
                $"A user holds at most {MaxPerUser} labels; this list has {set.Count} different ones."));
            return false;
        }

        normalized = set;
        return true;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,35}\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex Pattern();
}
