using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Orvano.Wire.Config;

/// <summary>One thing wrong with an <c>orvano.json</c> file.</summary>
/// <param name="Path">Where, such as <c>storage.buckets.avatars.max_file_size</c> or <c>webhooks[1].url</c>; empty for the whole file.</param>
/// <param name="Message">What is wrong, as a sentence fragment that follows the path.</param>
public sealed record ConfigProblem(string Path, string Message)
{
    /// <summary>The problem as one line: the path, then the message.</summary>
    public override string ToString() => Path.Length == 0 ? Message : $"{Path}: {Message}";
}

/// <summary>
/// The <c>orvano.json</c> format (spec 0075, AC-4): the one hand written JSON Schema embedded in Wire, and the validator
/// the CLI reads every file with. It knows exactly the keywords the schema uses (<see cref="Keywords"/>), so what the
/// schema says and what the reader accepts cannot drift; every problem is reported with its path.
/// </summary>
public static class ConfigSchema
{
    /// <summary>The schema's <c>$id</c>, also the URL the docs site serves it at.</summary>
    public const string Id = "https://orvano.dev/schema/orvano.json";

    /// <summary>The file name the contract export writes it under.</summary>
    public const string FileName = "orvano.schema.json";

    /// <summary>At most this many problems are reported for one file.</summary>
    public const int MaxProblems = 50;

    /// <summary>
    /// The keywords the validator implements; a test fails when the schema uses any other. <c>x-orvano-message</c> is an
    /// annotation other validators ignore: the message shown when a value fails that part of the schema.
    /// </summary>
    public static readonly IReadOnlySet<string> Keywords = new HashSet<string>(StringComparer.Ordinal)
    {
        "$schema", "$id", "$defs", "$ref", "title", "description", "x-orvano-message",
        "type", "properties", "required", "additionalProperties", "propertyNames", "items",
        "enum", "const", "pattern", "minLength", "maxLength", "minimum", "maximum", "minItems", "maxItems", "oneOf",
    };

    private static readonly Lazy<string> SchemaText = new(Load);
    private static readonly Lazy<JsonObject> SchemaRoot = new(() => (JsonObject)JsonNode.Parse(SchemaText.Value)!);
    private static readonly Dictionary<string, Regex> Patterns = new(StringComparer.Ordinal);
    private static readonly Lock PatternsLock = new();

    /// <summary>The schema's bytes as text, exactly as embedded (UTF-8, <c>\n</c> line ends).</summary>
    public static string Text => SchemaText.Value;

    /// <summary>The schema, parsed. Treat it as read only.</summary>
    public static JsonObject Root => SchemaRoot.Value;

    /// <summary>The problems with <paramref name="document"/>, at most <see cref="MaxProblems"/>; none when it is valid.</summary>
    public static IReadOnlyList<ConfigProblem> Validate(JsonNode? document)
    {
        var problems = new List<ConfigProblem>();
        Check(Root, document, "", problems);
        return problems.Count > MaxProblems ? problems[..MaxProblems] : problems;
    }

    /// <summary>A path one level down: <c>a.b</c>, or <c>a["doc.team"]</c> for a key that is not a plain name.</summary>
    public static string Child(string path, string key)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(key);
        var plain = key.Length > 0 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$' or '-');
        return plain
            ? path.Length == 0 ? key : $"{path}.{key}"
            : $"{path}[{JsonValue.Create(key).ToJsonString()}]";
    }

    /// <summary>A path into a list: <c>a[2]</c>.</summary>
    public static string Index(string path, int index) => $"{path}[{index.ToString(CultureInfo.InvariantCulture)}]";

    private static string Load()
    {
        using var stream = typeof(ConfigSchema).Assembly.GetManifestResourceStream(FileName)
            ?? throw new InvalidOperationException($"The embedded {FileName} is missing from Orvano.Wire.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    // Checks value against schema and adds what is wrong; answers whether it passed.
    private static bool Check(JsonObject schema, JsonNode? value, string path, List<ConfigProblem> problems)
    {
        if (schema["x-orvano-message"] is JsonValue message)
        {
            var inner = new List<ConfigProblem>();
            if (CheckCore(schema, value, path, inner))
            {
                return true;
            }

            // A problem deeper inside (a key or a field) keeps its own words; a wrong shape gets the message.
            if (inner.All(p => p.Path == path))
            {
                problems.Add(new ConfigProblem(path, message.GetValue<string>()));
            }
            else
            {
                problems.AddRange(inner);
            }

            return false;
        }

        return CheckCore(schema, value, path, problems);
    }

    private static bool CheckCore(JsonObject schema, JsonNode? value, string path, List<ConfigProblem> problems)
    {
        var before = problems.Count;
        if (schema["$ref"] is JsonValue reference)
        {
            Check(Resolve(reference.GetValue<string>()), value, path, problems);
        }

        if (schema["oneOf"] is JsonArray oneOf)
        {
            var matches = 0;
            foreach (var option in oneOf)
            {
                if (Check((JsonObject)option!, value, path, []))
                {
                    matches++;
                }
            }

            if (matches != 1)
            {
                problems.Add(new ConfigProblem(path, "does not have an allowed shape."));
            }
        }

        if (schema.ContainsKey("const") && !JsonNode.DeepEquals(schema["const"], value))
        {
            problems.Add(new ConfigProblem(path, $"must be {schema["const"]?.ToJsonString() ?? "null"}."));
            return false;
        }

        if (schema["enum"] is JsonArray allowed && !allowed.Any(a => JsonNode.DeepEquals(a, value)))
        {
            problems.Add(new ConfigProblem(path, $"must be one of: {string.Join(", ", allowed.Select(a => a is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : a?.ToJsonString() ?? "null"))}."));
            return false;
        }

        if (schema["type"] is { } type && !HasType(type, value))
        {
            problems.Add(new ConfigProblem(path, $"must be {Describe(type)}."));
            return false;
        }

        switch (value)
        {
            case JsonObject obj:
                CheckObject(schema, obj, path, problems);
                break;
            case JsonArray array:
                CheckArray(schema, array, path, problems);
                break;
            case JsonValue scalar when scalar.GetValueKind() == JsonValueKind.String:
                CheckString(schema, scalar.GetValue<string>(), path, problems);
                break;
            case JsonValue scalar when scalar.GetValueKind() == JsonValueKind.Number:
                CheckNumber(schema, scalar, path, problems);
                break;
        }

        return problems.Count == before;
    }

    private static void CheckObject(JsonObject schema, JsonObject obj, string path, List<ConfigProblem> problems)
    {
        var properties = schema["properties"] as JsonObject;
        if (schema["required"] is JsonArray required)
        {
            foreach (var name in required.Select(r => r!.GetValue<string>()))
            {
                if (!obj.ContainsKey(name))
                {
                    problems.Add(new ConfigProblem(Child(path, name), "is required."));
                }
            }
        }

        foreach (var (key, child) in obj)
        {
            var childPath = Child(path, key);
            if (schema["propertyNames"] is JsonObject names)
            {
                var keyProblems = new List<ConfigProblem>();
                if (!Check(names, JsonValue.Create(key), childPath, keyProblems))
                {
                    problems.Add(new ConfigProblem(childPath, $"is not a valid key here ({string.Join(" ", keyProblems.Select(p => p.Message))})"));
                    continue;
                }
            }

            if (properties?[key] is JsonObject property)
            {
                Check(property, child, childPath, problems);
            }
            else if (schema["additionalProperties"] is JsonObject additional)
            {
                Check(additional, child, childPath, problems);
            }
            else if (schema["additionalProperties"] is JsonValue open && open.GetValueKind() == JsonValueKind.False)
            {
                problems.Add(new ConfigProblem(childPath, "is not a field orvano.json has here."));
            }
        }
    }

    private static void CheckArray(JsonObject schema, JsonArray array, string path, List<ConfigProblem> problems)
    {
        if (schema["minItems"] is JsonValue min && array.Count < min.GetValue<int>())
        {
            problems.Add(new ConfigProblem(path, $"must hold at least {min.GetValue<int>()} entries."));
        }

        if (schema["maxItems"] is JsonValue max && array.Count > max.GetValue<int>())
        {
            problems.Add(new ConfigProblem(path, $"holds {array.Count} entries; at most {max.GetValue<int>()} are allowed."));
        }

        if (schema["items"] is JsonObject items)
        {
            for (var i = 0; i < array.Count; i++)
            {
                Check(items, array[i], Index(path, i), problems);
            }
        }
    }

    private static void CheckString(JsonObject schema, string text, string path, List<ConfigProblem> problems)
    {
        // Length in characters as people count them (code points), as JSON Schema does.
        var length = text.EnumerateRunes().Count();
        if (schema["minLength"] is JsonValue min && length < min.GetValue<int>())
        {
            problems.Add(new ConfigProblem(path, min.GetValue<int>() == 1 ? "must not be empty." : $"must be at least {min.GetValue<int>()} characters."));
        }

        if (schema["maxLength"] is JsonValue max && length > max.GetValue<int>())
        {
            problems.Add(new ConfigProblem(path, $"must be at most {max.GetValue<int>()} characters."));
        }

        if (schema["pattern"] is JsonValue pattern && !PatternOf(pattern.GetValue<string>()).IsMatch(text))
        {
            problems.Add(new ConfigProblem(path, $"must match {pattern.GetValue<string>()}."));
        }
    }

    private static void CheckNumber(JsonObject schema, JsonValue number, string path, List<ConfigProblem> problems)
    {
        var value = decimal.Parse(number.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);
        if (schema["minimum"] is JsonValue min && value < Number(min))
        {
            problems.Add(new ConfigProblem(path, $"must be at least {min.ToJsonString()}."));
        }

        if (schema["maximum"] is JsonValue max && value > Number(max))
        {
            problems.Add(new ConfigProblem(path, $"must be at most {max.ToJsonString()}."));
        }
    }

    private static decimal Number(JsonValue value) => decimal.Parse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static bool HasType(JsonNode type, JsonNode? value) => type switch
    {
        JsonArray types => types.Any(t => Is(t!.GetValue<string>(), value)),
        _ => Is(type.GetValue<string>(), value),
    };

    private static bool Is(string type, JsonNode? value) => type switch
    {
        "null" => value is null,
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value is JsonValue v && v.GetValueKind() == JsonValueKind.String,
        "boolean" => value is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "number" => value is JsonValue v && v.GetValueKind() == JsonValueKind.Number,
        "integer" => value is JsonValue v && v.GetValueKind() == JsonValueKind.Number
            && decimal.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && decimal.Truncate(d) == d,
        _ => throw new InvalidOperationException($"orvano.schema.json names the unknown type {type}."),
    };

    private static string Describe(JsonNode type) => type switch
    {
        JsonArray types => string.Join(" or ", types.Select(t => Describe(t!))),
        _ => type.GetValue<string>() switch
        {
            "null" => "null",
            "object" => "an object",
            "array" => "a list",
            "string" => "a string",
            "boolean" => "true or false",
            "integer" => "a whole number",
            "number" => "a number",
            var other => other,
        },
    };

    private static JsonObject Resolve(string reference)
    {
        const string Prefix = "#/$defs/";
        return reference.StartsWith(Prefix, StringComparison.Ordinal) && Root["$defs"]?[reference[Prefix.Length..]] is JsonObject target
            ? target
            : throw new InvalidOperationException($"orvano.schema.json has a $ref it cannot follow: {reference}.");
    }

    private static Regex PatternOf(string pattern)
    {
        lock (PatternsLock)
        {
            if (!Patterns.TryGetValue(pattern, out var regex))
            {
                // The schema's patterns are ECMA 262, where a final $ is the very end; in .NET it also matches before a
                // last newline, so it becomes \z. Otherwise the ones it uses mean the same.
                var net = pattern.EndsWith('$') && !pattern.EndsWith("\\$", StringComparison.Ordinal) ? pattern[..^1] + "\\z" : pattern;
                regex = new Regex(net, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
                Patterns[pattern] = regex;
            }

            return regex;
        }
    }
}
