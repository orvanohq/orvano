using System.Text.RegularExpressions;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Email.Topics;

/// <summary>The field rules of a topic (spec 0054, AC-1).</summary>
internal static partial class TopicRules
{
    public const int MaxName = 100;
    public const int MaxDescription = 500;

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,62}\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex KeyPattern();

    public static bool IsKey(string? key) => key is not null && KeyPattern().IsMatch(key);

    public static void CheckKey(string? key, List<FieldError> errors)
    {
        if (!IsKey(key))
        {
            errors.Add(new FieldError("body", "key", "invalid_format",
                "A topic key is 1 to 63 of a to z, 0 to 9, _ and -, starting with a letter or digit, such as news."));
        }
    }

    public static string? CheckName(string? name, List<FieldError> errors)
    {
        var trimmed = (name ?? "").Trim();
        var length = trimmed.EnumerateRunes().Count();
        if (length is < 1 or > MaxName || trimmed.Any(char.IsControl))
        {
            errors.Add(new FieldError("body", "name", "invalid", $"A topic name is 1 to {MaxName} characters, with no control characters."));
            return null;
        }

        return trimmed;
    }

    /// <summary>A description: at most 500 characters; line breaks are the only control characters allowed. Empty becomes null.</summary>
    public static bool CheckDescription(string? description, out string? value, List<FieldError> errors)
    {
        value = null;
        if (description is null)
        {
            return true;
        }

        var trimmed = description.Trim();
        if (trimmed.EnumerateRunes().Count() > MaxDescription || trimmed.Any(c => char.IsControl(c) && c is not '\n' and not '\r'))
        {
            errors.Add(new FieldError("body", "description", "invalid",
                $"A description is at most {MaxDescription} characters, with no control characters but line breaks."));
            return false;
        }

        value = trimmed.Length == 0 ? null : trimmed;
        return true;
    }
}
