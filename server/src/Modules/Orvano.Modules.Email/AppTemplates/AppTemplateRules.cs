using System.Text.RegularExpressions;
using Orvano.Modules.Email.Templates;
using Orvano.Modules.Email.Topics;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Email.AppTemplates;

/// <summary>
/// The content rules of app email templates and sends (spec 0056, AC-1, AC-2 and AC-7): the sizes, a one line subject, no NUL,
/// the four built in variables, and custom variables of 1 to 40 characters, at most 50 distinct names. The pattern is
/// spec 0017's <see cref="TemplateRules.Placeholder"/>, so <c>{{OrderId}}</c> or <c>{{order-id}}</c> is not a variable.
/// </summary>
internal static partial class AppTemplateRules
{
    public const int MaxSubject = 200;
    public const int MaxText = 50_000;
    public const int MaxHtml = 100_000;
    public const int MaxVariableName = 40;
    public const int MaxCustomNames = 50;

    /// <summary>The variables Orvano fills itself.</summary>
    public static readonly IReadOnlyList<string> BuiltIns = ["app_name", "email", "topic_name", "unsubscribe_url"];

    /// <summary>The built ins that exist only in a topic send.</summary>
    public static readonly IReadOnlyList<string> TopicOnlyNames = ["topic_name", "unsubscribe_url"];

    [GeneratedRegex("^[a-z_]{1,40}\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CustomName();

    public static bool IsBuiltIn(string name) => BuiltIns.Contains(name, StringComparer.Ordinal);

    /// <summary>Whether <paramref name="name"/> may be a custom variable: <c>a</c> to <c>z</c> and <c>_</c>, 1 to 40 long, not a built in.</summary>
    public static bool IsCustomName(string name) => CustomName().IsMatch(name) && !IsBuiltIn(name);

    /// <summary>Every variable name in the parts, in order of appearance, with the field it is in.</summary>
    private static IEnumerable<(string Field, string Name)> Names(string? subject, string? text, string? html)
    {
        foreach (var (field, value) in new[] { ("subject", subject), ("text", text), ("html", html) })
        {
            if (value is null)
            {
                continue;
            }

            foreach (Match match in TemplateRules.Placeholder().Matches(value))
            {
                yield return (field, match.Groups[1].Value);
            }
        }
    }

    /// <summary>The custom names the content uses, sorted, once each.</summary>
    public static IReadOnlyList<string> CustomNames(string? subject, string? text, string? html) =>
        [.. Names(subject, text, html).Select(n => n.Name).Where(n => !IsBuiltIn(n)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>Whether the content uses <c>topic_name</c> or <c>unsubscribe_url</c>, so it fits only a topic send.</summary>
    public static bool TopicOnly(string? subject, string? text, string? html) =>
        Names(subject, text, html).Any(n => TopicOnlyNames.Contains(n.Name, StringComparer.Ordinal));

    /// <summary>
    /// Checks the variable names in the content: a custom name longer than 40 characters, more than 50 distinct custom
    /// names, and (when <paramref name="topicAllowed"/> is false) a topic only name. One error per field at most.
    /// </summary>
    public static void CheckNames(string? subject, string? text, string? html, bool topicAllowed, List<FieldError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var flagged = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (field, name) in Names(subject, text, html))
        {
            if (flagged.Contains(field))
            {
                continue;
            }

            FieldError? error = null;
            if (!topicAllowed && TopicOnlyNames.Contains(name, StringComparer.Ordinal))
            {
                error = new FieldError("body", field, "unknown_variable", $"{{{{{name}}}}} works only in a topic send.");
            }
            else if (!IsBuiltIn(name) && name.Length > MaxVariableName)
            {
                error = new FieldError("body", field, "invalid_variable", $"A variable name is 1 to {MaxVariableName} of a to z and _.");
            }
            else if (!IsBuiltIn(name) && seen.Add(name) && seen.Count > MaxCustomNames)
            {
                error = new FieldError("body", field, "too_many_variables", $"The content may use at most {MaxCustomNames} custom variables.");
            }

            if (error is not null)
            {
                flagged.Add(field);
                errors.Add(error);
            }
        }
    }

    /// <summary>
    /// Checks the three content fields of a template or an inline send (sizes and a one line subject), then the names.
    /// A required field left out (null) answers <c>required</c>.
    /// </summary>
    public static void CheckContent(string? subject, string? text, string? html, bool topicAllowed, List<FieldError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var count = errors.Count;
        if (subject is null)
        {
            errors.Add(new FieldError("body", "subject", "required", "Send a subject, or a template."));
        }
        else if (subject.Length is < 1 or > MaxSubject)
        {
            errors.Add(new FieldError("body", "subject", "invalid_length", $"The subject must be 1 to {MaxSubject} characters."));
        }
        else if (subject.Contains('\r', StringComparison.Ordinal) || subject.Contains('\n', StringComparison.Ordinal))
        {
            errors.Add(new FieldError("body", "subject", "invalid_format", "The subject must be one line, with no line break."));
        }
        else if (TemplateRules.HasNul(subject))
        {
            errors.Add(TemplateRules.NulError("subject"));
        }

        if (text is null)
        {
            errors.Add(new FieldError("body", "text", "required", "Send a plain text body, or a template."));
        }
        else if (text.Length is < 1 or > MaxText)
        {
            errors.Add(new FieldError("body", "text", "invalid_length", $"The text must be 1 to {MaxText:N0} characters."));
        }
        else if (TemplateRules.HasNul(text))
        {
            errors.Add(TemplateRules.NulError("text"));
        }

        if (html is not null && html.Length is < 1 or > MaxHtml)
        {
            errors.Add(new FieldError("body", "html", "invalid_length", $"The HTML must be 1 to {MaxHtml:N0} characters, or left out."));
        }
        else if (html is not null && TemplateRules.HasNul(html))
        {
            errors.Add(TemplateRules.NulError("html"));
        }

        if (errors.Count == count)
        {
            CheckNames(subject, text, html, topicAllowed, errors);
        }
    }

    /// <summary>A template name: 1 to 100 characters with no control characters (the topic name rule).</summary>
    public static string? CheckName(string? name, List<FieldError> errors)
    {
        var count = errors.Count;
        var checkedName = TopicRules.CheckName(name, errors);
        if (errors.Count > count)
        {
            errors[^1] = errors[^1] with { Detail = $"A template name is 1 to {TopicRules.MaxName} characters, with no control characters." };
        }

        return checkedName;
    }

    public static void CheckKey(string? key, List<FieldError> errors)
    {
        if (!TopicRules.IsKey(key))
        {
            errors.Add(new FieldError("body", "key", "invalid_format",
                "A template key is 1 to 63 of a to z, 0 to 9, _ and -, starting with a letter or digit, such as order-shipped."));
        }
    }
}
