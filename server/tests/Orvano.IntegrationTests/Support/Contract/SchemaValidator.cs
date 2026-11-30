using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Orvano.IntegrationTests;

/// <summary>
/// A small JSON Schema checker for the keywords the contract generator emits, and nothing more (spec 0007, "If
/// JsonSchema.Net cannot be used": its binary release carries a maintenance fee agreement, so Orvano does not take it).
/// Knows <c>type</c> (also as a list), <c>const</c>, <c>properties</c>, <c>required</c>, <c>additionalProperties</c>,
/// <c>items</c>, <c>enum</c>, <c>pattern</c>, <c>$ref</c>, <c>anyOf</c>, <c>oneOf</c>, <c>minLength</c>,
/// <c>maxLength</c>, <c>minimum</c>, <c>maximum</c>, <c>minItems</c> and <c>maxItems</c>. <c>format</c> is not checked.
/// </summary>
public static class SchemaValidator
{
    /// <summary>The first place where the value breaks the schema, or null when it matches.</summary>
    /// <param name="document">The document that holds <c>#/components/...</c>, for references.</param>
    /// <param name="schema">The schema.</param>
    /// <param name="value">The value; a JSON <c>null</c> is a null node.</param>
    /// <param name="place">The JSON pointer of the value, for the message.</param>
    public static SchemaError? Validate(JsonObject document, JsonNode? schema, JsonNode? value, string place = "")
    {
        ArgumentNullException.ThrowIfNull(document);
        return Check(document, schema, value, place, 0);
    }

    private static SchemaError? Check(JsonObject document, JsonNode? schema, JsonNode? value, string place, int depth)
    {
        if (depth > 64)
        {
            throw new InvalidOperationException("The schema nests too deep.");
        }

        switch (schema)
        {
            case null:
                return null;
            case JsonValue boolean when boolean.TryGetValue<bool>(out var allowed):
                return allowed ? null : new SchemaError(place, "is not allowed here");
            case not JsonObject:
                return null;
        }

        var s = (JsonObject)schema;
        if (s["$ref"] is JsonValue reference && reference.TryGetValue<string>(out var target))
        {
            if (Check(document, Resolve(document, target), value, place, depth + 1) is { } inRef)
            {
                return inRef;
            }
        }

        if (s["type"] is { } type && !MatchesType(type, value))
        {
            return new SchemaError(place, $"is {Describe(value)}, expected {type.ToJsonString()}");
        }

        if (s.TryGetPropertyValue("const", out var constant) && !JsonNode.DeepEquals(constant, value))
        {
            return new SchemaError(place, $"must be {constant?.ToJsonString() ?? "null"}");
        }

        if (s["enum"] is JsonArray options && !options.Any(o => JsonNode.DeepEquals(o, value)))
        {
            return new SchemaError(place, $"is {value?.ToJsonString() ?? "null"}, not one of {options.ToJsonString()}");
        }

        if (s["anyOf"] is JsonArray anyOf && !anyOf.Any(option => Check(document, option, value, place, depth + 1) is null))
        {
            return anyOf.Select(option => Check(document, option, value, place, depth + 1)).OfType<SchemaError>().First();
        }

        if (s["oneOf"] is JsonArray oneOf)
        {
            var results = oneOf.Select(option => Check(document, option, value, place, depth + 1)).ToList();
            var matches = results.Count(r => r is null);
            if (matches == 0)
            {
                return results.OfType<SchemaError>().First();
            }

            if (matches > 1)
            {
                return new SchemaError(place, "matches more than one option of oneOf");
            }
        }

        switch (value)
        {
            case JsonObject obj:
                return CheckObject(document, s, obj, place, depth);
            case JsonArray array:
                return CheckArray(document, s, array, place, depth);
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                return CheckString(s, v.GetValue<string>(), place);
            case JsonValue v when v.GetValueKind() == JsonValueKind.Number:
                return CheckNumber(s, v.GetValue<decimal>(), place);
            default:
                return null;
        }
    }

    private static SchemaError? CheckObject(JsonObject document, JsonObject s, JsonObject obj, string place, int depth)
    {
        foreach (var name in (s["required"] as JsonArray ?? []).Select(r => r!.GetValue<string>()))
        {
            if (!obj.ContainsKey(name))
            {
                return new SchemaError(place + "/" + Escape(name), "is required and missing");
            }
        }

        var properties = s["properties"] as JsonObject;
        foreach (var (name, child) in obj)
        {
            var at = place + "/" + Escape(name);
            if (properties is not null && properties.TryGetPropertyValue(name, out var propertySchema))
            {
                if (Check(document, propertySchema, child, at, depth + 1) is { } error)
                {
                    return error;
                }
            }
            else if (s.TryGetPropertyValue("additionalProperties", out var additional) && additional is not null)
            {
                if (additional is JsonValue flag && flag.TryGetValue<bool>(out var allowed))
                {
                    if (!allowed)
                    {
                        return new SchemaError(at, "is a field the contract does not name");
                    }
                }
                else if (Check(document, additional, child, at, depth + 1) is { } error)
                {
                    return error;
                }
            }
        }

        return null;
    }

    private static SchemaError? CheckArray(JsonObject document, JsonObject s, JsonArray array, string place, int depth)
    {
        if (s["minItems"] is JsonValue min && array.Count < min.GetValue<int>())
        {
            return new SchemaError(place, $"has {array.Count} items, fewer than {min}");
        }

        if (s["maxItems"] is JsonValue max && array.Count > max.GetValue<int>())
        {
            return new SchemaError(place, $"has {array.Count} items, more than {max}");
        }

        if (s["items"] is { } items)
        {
            for (var i = 0; i < array.Count; i++)
            {
                if (Check(document, items, array[i], place + "/" + i.ToString(CultureInfo.InvariantCulture), depth + 1) is { } error)
                {
                    return error;
                }
            }
        }

        return null;
    }

    private static SchemaError? CheckString(JsonObject s, string text, string place)
    {
        var length = text.EnumerateRunes().Count();
        if (s["minLength"] is JsonValue min && length < min.GetValue<int>())
        {
            return new SchemaError(place, $"is shorter than {min}");
        }

        if (s["maxLength"] is JsonValue max && length > max.GetValue<int>())
        {
            return new SchemaError(place, $"is longer than {max}");
        }

        if (s["pattern"] is JsonValue pattern && !Regex.IsMatch(text, pattern.GetValue<string>(), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
        {
            return new SchemaError(place, $"does not match the pattern {pattern}");
        }

        return null;
    }

    private static SchemaError? CheckNumber(JsonObject s, decimal number, string place)
    {
        if (s["minimum"] is JsonValue min && number < min.GetValue<decimal>())
        {
            return new SchemaError(place, $"is below the minimum {min}");
        }

        if (s["maximum"] is JsonValue max && number > max.GetValue<decimal>())
        {
            return new SchemaError(place, $"is above the maximum {max}");
        }

        return null;
    }

    private static bool MatchesType(JsonNode type, JsonNode? value) => type switch
    {
        JsonArray list => list.Any(t => t is not null && MatchesType(t, value)),
        JsonValue one => one.GetValue<string>() switch
        {
            "null" => value is null,
            "object" => value is JsonObject,
            "array" => value is JsonArray,
            "string" => value is JsonValue v && v.GetValueKind() == JsonValueKind.String,
            "boolean" => value is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
            "number" => value is JsonValue v && v.GetValueKind() == JsonValueKind.Number,
            "integer" => value is JsonValue v && v.GetValueKind() == JsonValueKind.Number && decimal.Truncate(v.GetValue<decimal>()) == v.GetValue<decimal>(),
            _ => false,
        },
        _ => false,
    };

    private static JsonNode? Resolve(JsonObject document, string reference)
    {
        if (!reference.StartsWith("#/", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Only local references are supported, not '{reference}'.");
        }

        JsonNode? current = document;
        foreach (var part in reference[2..].Split('/'))
        {
            var key = part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            current = current is JsonObject o && o.TryGetPropertyValue(key, out var next) ? next
                : throw new InvalidOperationException($"The reference '{reference}' points to nothing.");
        }

        return current;
    }

    private static string Describe(JsonNode? value) => value switch
    {
        null => "null",
        JsonObject => "an object",
        JsonArray => "an array",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => "a string",
            JsonValueKind.Number => "a number",
            _ => "a boolean",
        },
        _ => "a value",
    };

    private static string Escape(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}

/// <summary>Where a value breaks its schema.</summary>
/// <param name="Place">The JSON pointer of the offending place; empty for the root.</param>
/// <param name="Message">What is wrong there.</param>
public sealed record SchemaError(string Place, string Message);
