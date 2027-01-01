using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Orvano.Infrastructure.Redaction;

/// <summary>
/// Marks a constant that holds the prefix of a secret Orvano issues (spec 0065, AC-4). <see cref="CredentialPatterns"/> must
/// blank every marked prefix; a reflection test checks it.
/// </summary>
[AttributeUsage(AttributeTargets.Field, AllowMultiple = false)]
public sealed class SecretPrefixAttribute : Attribute;

/// <summary>
/// The credential patterns every stored log line passes (spec 0065, AC-4): Orvano's own secret prefixes, JSON Web Token
/// shaped text, <c>Bearer</c> and <c>Basic</c> values, cookie headers, <c>password=</c> style pairs, a URL's user info
/// password and secret query parameters; and, in structured fields, the whole value of a sensitive member name. Each match
/// becomes <c>[redacted]</c>. Every pattern runs in linear time (<see cref="RegexOptions.NonBacktracking"/>). Pure.
/// </summary>
public static class CredentialPatterns
{
    /// <summary>What a hidden value is shown as.</summary>
    public const string Redacted = "[redacted]";

    /// <summary>The secret prefixes Orvano issues, each with the characters that may follow it.</summary>
    public static readonly IReadOnlyList<string> Prefixes = ["ork_", "ora_", "orl_", "orr_", "orc_", "ore_", "orf_", "whsec_"];

    private const RegexOptions Options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
    private const RegexOptions Folded = Options | RegexOptions.IgnoreCase;

    // The names whose value is hidden, as the end of a longer name too (DB_PASSWORD, x-api-key, next_page_token), up to the = or :.
    private const string PairNames = @"password|passwd|pwd|passphrase|secret|token|api[_\-]?key|private[_\-]?key|secret[_\-]?(access[_\-]?)?key";
    private const string PairLead = @"(\b[A-Za-z0-9_\-]*(" + PairNames + @")(\\*[""'])?\s*[=:]\s*)";

    // The same value inside a JSON string, its quotes (Q) escaped once: an inner quote then has 3, 7, 11... backslashes. Deeper
    // (JSON in JSON in a JSON string) an inner quote has 4 or more; a value that ends with a backslash may hide what follows it too.
    private const string EscapedOnce = @"\\Q([^Q\\]|\\+[^Q\\]|(\\{4})*\\{3}Q)+((\\{4})*\\Q)?";
    private const string EscapedMore = @"(?<open>\\{2,}Q)([^Q\\]|\\+[^Q\\]|\\{4,}Q)+(\\+Q)?";

    // Whole token replacements, then value replacements that keep their lead in group 1.
    private static readonly (Regex Pattern, string Replacement)[] Rules =
    [
        // ork_, ora_, orl_, orr_, orc_, ore_: 48 Crockford base32 characters (any case, at least 16, to catch a cut one).
        (new Regex(@"\bor[kalrce]_[0-9A-Za-z]{16,}", Options), Redacted),

        // orf_: base64url payload, a dot and the base64url tag.
        (new Regex(@"\borf_[A-Za-z0-9_\-]{16,}(\.[A-Za-z0-9_\-]*)?", Options), Redacted),

        // whsec_: base64.
        (new Regex(@"\bwhsec_[A-Za-z0-9+/=]{16,}", Options), Redacted),

        // A JSON Web Token: three base64url segments, the first a JSON object.
        (new Regex(@"\beyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]*", Options), Redacted),

        // Authorization schemes.
        (new Regex(@"(\b(bearer|basic)\s+)[^\s""',;]+", Folded), "$1" + Redacted),

        // Cookie headers written as text.
        (new Regex(@"(\b(set-)?cookie\s*:\s*)[^\r\n]+", Folded), "$1" + Redacted),

        // "secret": "...", password='...': a quoted value to its closing quote (an escaped one does not close it), or to the end.
        (new Regex(PairLead + @"""([^""\\]|\\[\s\S])+""?", Folded), "$1\"" + Redacted + "\""),
        (new Regex(PairLead + @"'([^'\\]|\\[\s\S])+'?", Folded), "$1'" + Redacted + "'"),

        // \"secret\": \"...\": the same pairs inside a JSON string.
        (Escaped(EscapedOnce, '"'), "$1\\\"" + Redacted + "\\\""),
        (Escaped(EscapedOnce, '\''), "$1\\'" + Redacted + "\\'"),
        (Escaped(EscapedMore, '"'), "$1${open}" + Redacted + "${open}"),
        (Escaped(EscapedMore, '\''), "$1${open}" + Redacted + "${open}"),

        // password=..., api_key: ... with no quotes, escaped ones included.
        (new Regex(PairLead + @"\\*[^\s""',;&#\\][^\s""',;&#]*", Folded), "$1" + Redacted),

        // The password in a URL's user info: the user may be empty, and the last @ before the path ends it.
        (new Regex(@"(://[^/?#\s:@]*:)[^/?#\s]+@", Options), "$1" + Redacted + "@"),

        // Secret query parameters (signed file links carry signature, spec 0043).
        (new Regex(@"([?&](signature|sig|token|access_token|refresh_token|apikey|api_key|key)=)[^&\s#""']+", Folded), "$1" + Redacted),
    ];

    // Folded (lowercase, no - or _). A member name that ends with one is sensitive, so access_token and db_password are too.
    private static readonly string[] SensitiveNames =
    [
        "password", "passwd", "pwd", "passphrase", "secret", "token", "authorization", "cookie", "apikey", "privatekey", "secretkey", "secretaccesskey", "signature",
    ];

    private static Regex Escaped(string value, char quote) => new(PairLead + value.Replace('Q', quote), Folded);

    /// <summary>The text with every credential pattern blanked.</summary>
    public static string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return text;
        }

        foreach (var (pattern, replacement) in Rules)
        {
            text = pattern.Replace(text, replacement);
        }

        return text;
    }

    /// <summary>
    /// Whether a structured field's name is sensitive: case insensitive, with <c>-</c> and <c>_</c> ignored, it is
    /// or ends with <c>password</c>, <c>secret</c>, <c>token</c>, <c>authorization</c>, <c>cookie</c>, <c>api_key</c> and the like.
    /// </summary>
    public static bool IsSensitiveName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var folded = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (c is not '-' and not '_')
            {
                folded.Append(char.ToLowerInvariant(c));
            }
        }

        var bare = folded.ToString();
        return SensitiveNames.Any(sensitive => bare.EndsWith(sensitive, StringComparison.Ordinal));
    }

    /// <summary>
    /// A JSON object with every string redacted and the value of every sensitive member replaced by <c>"[redacted]"</c>;
    /// <see langword="null"/> when <paramref name="json"/> is not a JSON object.
    /// </summary>
    public static string? RedactJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                WriteRedacted(writer, document.RootElement);
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Writes <paramref name="element"/> with every string redacted and sensitive members hidden.</summary>
    public static void WriteRedacted(Utf8JsonWriter writer, JsonElement element)
    {
        ArgumentNullException.ThrowIfNull(writer);
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(Redact(property.Name));
                    if (IsSensitiveName(property.Name) && property.Value.ValueKind is not JsonValueKind.Null)
                    {
                        writer.WriteStringValue(Redacted);
                    }
                    else
                    {
                        WriteRedacted(writer, property.Value);
                    }
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteRedacted(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(Redact(element.GetString()!));
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
