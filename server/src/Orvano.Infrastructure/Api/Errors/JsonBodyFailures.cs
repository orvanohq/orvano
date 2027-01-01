using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Wire.Errors;
using Orvano.Wire.Json;

namespace Orvano.Infrastructure.Api.Errors;

/// <summary>
/// Explains why a JSON body failed to bind (spec 0006, "JSON body failures"): broken JSON or text, unknown fields, missing
/// required fields, or a field of the wrong type. Works on the body stage 9 buffered, against the body type's
/// <see cref="JsonTypeInfo"/>. Never repeats a sent value.
/// </summary>
internal static class JsonBodyFailures
{
    private const int MaxDepth = 64;
    private const int MaxAllowedNames = 20;

    public static ApiException Explain(ReadOnlyMemory<byte> body, Type? bodyType, JsonSerializerOptions options, JsonException exception)
    {
        if (body.Length == 0)
        {
            return new ApiException(PlatformErrors.RequestInvalid, "A JSON body is required.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
        }
        catch (JsonException parse)
        {
            return new ApiException(PlatformErrors.RequestInvalid,
                $"The body is not valid JSON (line {(parse.LineNumber ?? 0) + 1}, position {(parse.BytePositionInLine ?? 0) + 1}).");
        }

        using (document)
        {
            // A name that cannot be read has no path to report, so neither has a value.
            if (!JsonText.IsWhole(document.RootElement))
            {
                return new ApiException(PlatformErrors.RequestInvalid,
                    "The body is not valid JSON: a string or a name holds half a surrogate pair or bytes that are not UTF-8.");
            }

            if (bodyType is not null)
            {
                var root = options.GetTypeInfo(bodyType);

                var unknown = new List<(string Path, string Name, JsonTypeInfo Owner)>();
                Walk(document.RootElement, root, options, "", 0, (path, name, owner) => unknown.Add((path, name, owner)), null);
                if (unknown.Count > 0)
                {
                    var (firstPath, firstName, owner) = unknown[0];
                    return new ApiException(
                        PlatformErrors.RequestUnknownField,
                        unknown.Count == 1 ? $"The field '{firstPath}' is not known." : $"The field '{firstPath}' and {unknown.Count - 1} more are not known.",
                        Suggest(firstName, owner),
                        [.. unknown.Select(u => new FieldError("body", u.Path, "unknown_field", "This field is not known."))]);
                }

                var missing = new List<string>();
                Walk(document.RootElement, root, options, "", 0, null, missing.Add);
                if (missing.Count > 0)
                {
                    return new ApiException(
                        PlatformErrors.ValidationFailed,
                        ErrorDefinitionExtensions.FieldCountDetail(missing.Count),
                        errors: [.. missing.Select(path => new FieldError("body", path, "required", "This field is required."))]);
                }
            }
        }

        var path = OptionalJsonException.PathOf(exception);
        var field = path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : path.TrimStart('$');
        return new ApiException(
            PlatformErrors.ValidationFailed,
            ErrorDefinitionExtensions.FieldCountDetail(1),
            errors: [new FieldError("body", field, "invalid_type", "This field has the wrong type or may not be null.")]);
    }

    // One walk serves both passes: unknown names (onUnknown) and missing required names (onMissing).
    private static void Walk(JsonElement element, JsonTypeInfo typeInfo, JsonSerializerOptions options, string path, int depth,
        Action<string, string, JsonTypeInfo>? onUnknown, Action<string>? onMissing)
    {
        if (depth > MaxDepth)
        {
            return;
        }

        typeInfo = Unwrap(typeInfo, options);
        switch (typeInfo.Kind)
        {
            case JsonTypeInfoKind.Object when element.ValueKind == JsonValueKind.Object:
                var properties = typeInfo.Properties.ToDictionary(prop => prop.Name, StringComparer.Ordinal);
                var present = new HashSet<string>(StringComparer.Ordinal);
                foreach (var member in element.EnumerateObject())
                {
                    present.Add(member.Name);
                    var memberPath = path.Length == 0 ? member.Name : $"{path}.{member.Name}";
                    if (!properties.TryGetValue(member.Name, out var property))
                    {
                        onUnknown?.Invoke(memberPath, member.Name, typeInfo);
                        continue;
                    }

                    Walk(member.Value, options.GetTypeInfo(property.PropertyType), options, memberPath, depth + 1, onUnknown, onMissing);
                }

                if (onMissing is not null)
                {
                    foreach (var property in typeInfo.Properties)
                    {
                        var required = property.IsRequired || property.AssociatedParameter is { HasDefaultValue: false };
                        if (required && !present.Contains(property.Name))
                        {
                            onMissing(path.Length == 0 ? property.Name : $"{path}.{property.Name}");
                        }
                    }
                }

                break;

            case JsonTypeInfoKind.Enumerable when element.ValueKind == JsonValueKind.Array && typeInfo.ElementType is { } elementType:
                var itemInfo = options.GetTypeInfo(elementType);
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    Walk(item, itemInfo, options, $"{path}[{index}]", depth + 1, onUnknown, onMissing);
                    index++;
                }

                break;

            default:
                // A dictionary, JsonElement, JsonNode, object or a simple value is not walked.
                break;
        }
    }

    private static JsonTypeInfo Unwrap(JsonTypeInfo typeInfo, JsonSerializerOptions options)
    {
        var type = typeInfo.Type;
        var inner = Nullable.GetUnderlyingType(type) ?? Optional.InnerType(type);
        return inner is null ? typeInfo : Unwrap(options.GetTypeInfo(inner), options);
    }

    private static string Suggest(string unknown, JsonTypeInfo owner)
    {
        var names = owner.Properties.Select(p => p.Name).Order(StringComparer.Ordinal).ToList();
        var best = names
            .Select(name => (Name: name, Distance: EditDistance(unknown, name)))
            .Where(candidate => candidate.Distance <= 2)
            .OrderBy(candidate => candidate.Distance)
            .ThenBy(candidate => candidate.Name, StringComparer.Ordinal)
            .FirstOrDefault();

        return best.Name is not null
            ? $"Did you mean '{best.Name}'?"
            : names.Count == 0 ? "This object takes no fields." : $"Allowed fields: {string.Join(", ", names.Take(MaxAllowedNames))}.";
    }

    internal static int EditDistance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}
