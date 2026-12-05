using System.Globalization;
using System.Text;

namespace Orvano.SdkGen.Model;

/// <summary>
/// The casing rules of spec 0015 ("Naming rules"). A group, method or wire name is split on <c>_</c>, a code or enum
/// value also on <c>.</c>, a header on <c>-</c>; acronyms get no special treatment.
/// </summary>
internal static class Naming
{
    /// <summary>The words of a name: split on <c>_</c>, <c>.</c>, <c>-</c> and spaces, empty parts dropped.</summary>
    public static IReadOnlyList<string> Words(string name) =>
        name.Split(['_', '.', '-', ' '], StringSplitOptions.RemoveEmptyEntries);

    /// <summary><c>api_key</c> gives <c>ApiKey</c>.</summary>
    public static string Pascal(string name) => string.Concat(Words(name).Select(Capitalize));

    /// <summary><c>get_current</c> gives <c>getCurrent</c>.</summary>
    public static string Camel(string name)
    {
        var words = Words(name);
        if (words.Count == 0)
        {
            return "";
        }

        return Lower(words[0]) + string.Concat(words.Skip(1).Select(Capitalize));
    }

    /// <summary><c>api_key</c> gives <c>api-key</c>.</summary>
    public static string Kebab(string name) => string.Join('-', Words(name).Select(w => w.ToLowerInvariant()));

    /// <summary><c>api_key</c> gives <c>api_key</c>.</summary>
    public static string Snake(string name) => string.Join('_', Words(name).Select(w => w.ToLowerInvariant()));

    /// <summary>
    /// The name of an operation header parameter: without a leading <c>Orvano-</c>, with <c>-</c> as word break, in
    /// snake_case (<c>Orvano-Invitation-Token</c> gives <c>invitation_token</c>).
    /// </summary>
    public static string HeaderName(string header)
    {
        var name = header.StartsWith("Orvano-", StringComparison.OrdinalIgnoreCase) ? header["Orvano-".Length..] : header;
        return string.Join('_', Words(name).Select(w => w.ToLowerInvariant()));
    }

    /// <summary>A schema name with a trailing <c>Body</c> dropped (<c>ProjectBody</c> gives <c>Project</c>).</summary>
    public static string ModelName(string schemaName) =>
        schemaName.Length > 4 && schemaName.EndsWith("Body", StringComparison.Ordinal) ? schemaName[..^4] : schemaName;

    private static string Capitalize(string word) =>
        word.Length == 0 ? word : char.ToUpper(word[0], CultureInfo.InvariantCulture) + word[1..];

    private static string Lower(string word) =>
        word.Length == 0 ? word : char.ToLower(word[0], CultureInfo.InvariantCulture) + word[1..];

    /// <summary>Whether the text is an identifier in both languages: letters, digits and <c>_</c>, not starting with a digit.</summary>
    public static bool IsIdentifier(string text)
    {
        if (text.Length == 0 || char.IsAsciiDigit(text[0]))
        {
            return false;
        }

        foreach (var c in text)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Joins words with an ordinal sort, for stable messages.</summary>
    public static string List(IEnumerable<string> items)
    {
        var builder = new StringBuilder();
        foreach (var item in items)
        {
            if (builder.Length > 0)
            {
                builder.Append(", ");
            }

            builder.Append(item);
        }

        return builder.ToString();
    }
}
