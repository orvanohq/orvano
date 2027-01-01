using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Orvano.Wire.Mcp;

/// <summary>
/// The value only scrub every dynamic resource passes (spec 0069, "Redaction"): in string values, never member names,
/// Orvano's secret prefixes followed by 16 or more token characters become <c>&lt;prefix&gt;[redacted]</c>, JWT shaped
/// text becomes <c>[redacted]</c>, and the password in a URL's user info becomes <c>[redacted]</c>. Numbers, booleans and
/// names are never changed, so a sign in switch named <c>password</c> stays a boolean. Linear time; pure.
/// </summary>
public static partial class McpRedaction
{
    /// <summary>What a hidden value is shown as.</summary>
    public const string Redacted = "[redacted]";

    /// <summary>The secret prefixes Orvano issues; a test checks they equal the log redaction's list.</summary>
    public static readonly IReadOnlyList<string> Prefixes = ["ork_", "ora_", "orl_", "orr_", "orc_", "ore_", "orf_", "whsec_"];

    /// <summary>Scrubs every string value in <paramref name="node"/> in place.</summary>
    public static void Scrub(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    var child = obj[key];
                    if (child is JsonValue value && value.TryGetValue(out string? text))
                    {
                        var scrubbed = Text(text);
                        if (!ReferenceEquals(scrubbed, text))
                        {
                            obj[key] = scrubbed;
                        }
                    }
                    else
                    {
                        Scrub(child);
                    }
                }

                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonValue value && value.TryGetValue(out string? text))
                    {
                        var scrubbed = Text(text);
                        if (!ReferenceEquals(scrubbed, text))
                        {
                            array[i] = scrubbed;
                        }
                    }
                    else
                    {
                        Scrub(array[i]);
                    }
                }

                break;
        }
    }

    /// <summary>The text with every secret shape replaced; the same instance when nothing matched.</summary>
    public static string Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        // A token is longer than this; a password in a URL is hidden at any length.
        if (text.Length < 16 && !text.Contains("://", StringComparison.Ordinal))
        {
            return text;
        }

        var result = Prefixed().Replace(text, m => m.Groups["prefix"].Value + Redacted);
        result = Jwt().Replace(result, Redacted);
        result = UserInfo().Replace(result, "$1" + Redacted + "@");
        return result == text ? text : result;
    }

    [GeneratedRegex(@"\b(?<prefix>or[kalrcef]_|whsec_)[A-Za-z0-9_\-.+/=]{16,}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Prefixed();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]*", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Jwt();

    [GeneratedRegex(@"(://[^/?#\s:@]*:)[^/?#\s]+@", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex UserInfo();
}
