using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Wire.Mcp;

namespace Orvano.Wire.Config;

/// <summary>
/// Keeps secrets out of <c>orvano.json</c> and out of what the config commands print (spec 0075, AC-3 and AC-28): the
/// second wall that refuses secret shaped strings in a file, the scrub for server text, and the cut URL form.
/// </summary>
public static class ConfigSecrets
{
    /// <summary>The refusal of a secret shaped string.</summary>
    public const string Refusal = "looks like a secret. Keep secrets out of orvano.json: write {\"env\": \"NAME\"} and set the variable.";

    /// <summary>
    /// Whether <paramref name="text"/> holds one of Orvano's secret prefixes followed by 16 or more token characters
    /// (<see cref="McpRedaction.Prefixes"/>), a JWT shaped value, or a URL with a password in its user info.
    /// </summary>
    public static bool LooksSecret(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return !ReferenceEquals(McpRedaction.Text(text), text);
    }

    /// <summary>Every string value in <paramref name="document"/> that looks like a secret, by path. The value is never repeated.</summary>
    public static IReadOnlyList<ConfigProblem> Find(JsonNode? document)
    {
        var problems = new List<ConfigProblem>();
        Walk(document, "", problems);
        return problems;
    }

    /// <summary>Server text (a refused check's detail, hint or field error) with every secret shape replaced.</summary>
    public static string Scrub(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return McpRedaction.Text(text);
    }

    /// <summary>Whether a webhook URL carries user info or a query, which <c>orvano pull</c> writes only as an environment reference.</summary>
    public static bool NeedsEnv(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            ? parsed.UserInfo.Length > 0 || parsed.Query.Length > 0
            : url.Contains('@', StringComparison.Ordinal) || url.Contains('?', StringComparison.Ordinal);
    }

    /// <summary>A URL as the config commands print it: user info dropped, a query shown as <c>?redacted</c>, scrubbed.</summary>
    public static string ShowUrl(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Host.Length == 0)
        {
            return McpRedaction.Redacted;
        }

        var origin = parsed.IsDefaultPort ? $"{parsed.Scheme}://{parsed.Host}" : $"{parsed.Scheme}://{parsed.Host}:{parsed.Port}";
        var shown = origin + parsed.AbsolutePath + (parsed.Query.Length > 0 ? "?redacted" : "");
        return McpRedaction.Text(shown);
    }

    private static void Walk(JsonNode? node, string path, List<ConfigProblem> problems)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj)
                {
                    Walk(child, ConfigSchema.Child(path, key), problems);
                }

                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    Walk(array[i], ConfigSchema.Index(path, i), problems);
                }

                break;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String && LooksSecret(value.GetValue<string>()):
                problems.Add(new ConfigProblem(path, Refusal));
                break;
        }
    }
}
