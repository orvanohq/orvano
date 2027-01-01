using System.Text.RegularExpressions;
using Orvano.Contracts;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Email.Templates;

/// <summary>One variable a template may use, and whether it must appear in the HTML and the text.</summary>
internal sealed record TemplateVariable(string Name, bool Required);

/// <summary>
/// What a template may hold (spec 0017, AC-8): only the kind's variables, its required one (<c>link</c>, or <c>code</c>
/// for <c>passcode</c>) in both the HTML and the text, and the sizes of each field. The renderer and the checks use the
/// same pattern, so a stored template never meets a variable the renderer does not know.
/// </summary>
internal static partial class TemplateRules
{
    public const int MaxSubject = 200;
    public const int MaxHtml = 100_000;
    public const int MaxText = 50_000;

    /// <summary><c>{{</c>, optional spaces, a name of <c>[a-z_]+</c>, optional spaces, <c>}}</c>. Nothing else is special.</summary>
    [GeneratedRegex(@"\{\{ *([a-z_]+) *\}\}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    public static partial Regex Placeholder();

    private static readonly string[] Shared = ["app_name", "email"];

    public static string RequiredOf(AuthEmailKind kind) => kind == AuthEmailKind.Passcode ? "code" : "link";

    /// <summary>The kind's variables, the required one first.</summary>
    public static IReadOnlyList<TemplateVariable> VariablesOf(AuthEmailKind kind) =>
    [
        new(RequiredOf(kind), true),
        .. Shared.Select(n => new TemplateVariable(n, false)),
        new("expires_in", false),
        new("expires_in_minutes", false),
    ];

    /// <summary>Checks the three fields together; adds one error per bad field and answers whether all were good.</summary>
    public static bool Check(AuthEmailKind kind, string subject, string html, string text, List<FieldError> errors)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(errors);
        var count = errors.Count;
        var names = VariablesOf(kind).Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
        var required = RequiredOf(kind);

        if (subject.Length is < 1 or > MaxSubject)
        {
            errors.Add(new FieldError("body", "subject", "invalid_length", $"The subject must be 1 to {MaxSubject} characters."));
        }
        else if (subject.Contains('\r', StringComparison.Ordinal) || subject.Contains('\n', StringComparison.Ordinal))
        {
            errors.Add(new FieldError("body", "subject", "invalid_format", "The subject must be one line, with no line break."));
        }
        else if (HasNul(subject))
        {
            errors.Add(NulError("subject"));
        }
        else if (Unknown(subject, names) is { } unknownInSubject)
        {
            errors.Add(UnknownError("subject", unknownInSubject, kind));
        }

        CheckBody("html", html, MaxHtml, names, required, kind, errors);
        CheckBody("text", text, MaxText, names, required, kind, errors);
        return errors.Count == count;
    }

    private static void CheckBody(string field, string value, int max, HashSet<string> names, string required, AuthEmailKind kind, List<FieldError> errors)
    {
        if (value.Length < 1 || value.Length > max)
        {
            errors.Add(new FieldError("body", field, "invalid_length", $"The {field} must be 1 to {max:N0} characters."));
        }
        else if (HasNul(value))
        {
            errors.Add(NulError(field));
        }
        else if (Unknown(value, names) is { } unknown)
        {
            errors.Add(UnknownError(field, unknown, kind));
        }
        else if (!Placeholder().Matches(value).Any(m => m.Groups[1].Value == required))
        {
            errors.Add(new FieldError("body", field, "missing_variable", $"The {field} must contain {{{{{required}}}}}: without it the email is useless."));
        }
    }

    /// <summary>Whether the text holds the NUL character, which Postgres cannot store.</summary>
    public static bool HasNul(string value) => value.Contains('\0', StringComparison.Ordinal);

    public static FieldError NulError(string field) =>
        new("body", field, "invalid_format", $"The {field} must not contain the character U+0000.");

    private static string? Unknown(string value, HashSet<string> names) =>
        Placeholder().Matches(value).Select(m => m.Groups[1].Value).FirstOrDefault(n => !names.Contains(n));

    private static FieldError UnknownError(string field, string name, AuthEmailKind kind) =>
        new("body", field, "unknown_variable",
            $"{{{{{name}}}}} is not a variable of the {kind.ToName()} email. Use {string.Join(", ", VariablesOf(kind).Select(v => $"{{{{{v.Name}}}}}"))}.");
}
