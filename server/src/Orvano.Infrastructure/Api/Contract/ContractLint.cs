using System.Text.Json.Nodes;

namespace Orvano.Infrastructure.Api.Contract;

/// <summary>
/// Checks the finished OpenAPI document (spec 0007, "Endpoint rules and the lint"): every operation describes a
/// success response, every body is a named type, every error response is a problem, and every <c>$ref</c> resolves.
/// </summary>
internal static class ContractLint
{
    public static IReadOnlyList<string> Check(JsonObject openApi)
    {
        ArgumentNullException.ThrowIfNull(openApi);
        var violations = new List<string>();
        foreach (var (path, method, operation) in Operations(openApi))
        {
            var name = $"{method.ToUpperInvariant()} {path}";
            var responses = operation["responses"] as JsonObject ?? [];
            // Spec 0042: a WebSocket upgrade's success is its 101.
            var websocket = operation[ContractOperationTransformer.WebSocketExtension]?.GetValue<bool>() == true;
            var successes = responses.Where(r => r.Key.StartsWith('2') || (websocket && r.Key == "101")).ToList();
            if (successes.Count == 0)
            {
                violations.Add($"{name}: describes no success response.");
            }

            var bodies = new List<JsonNode?>();
            bodies.AddRange(Schemas(operation["requestBody"]));
            foreach (var (_, response) in successes)
            {
                bodies.AddRange(Schemas(response));
            }

            if (bodies.Any(schema => !IsNamed(schema)))
            {
                violations.Add($"{name}: has a body that is not a named type.");
            }

            // A bare error result (TypedResults.NotFound()) describes a status with no body, but the pipeline answers
            // it with a problem. Errors go through an ErrorDefinition and WithErrors, which describe the problem body.
            foreach (var (status, response) in responses.Where(r => r.Key[0] is '4' or '5'))
            {
                if (response is JsonObject r && !r.ContainsKey("$ref") && r["content"]?["application/problem+json"] is null)
                {
                    violations.Add($"{name}: answers {status} without a problem body (return an ErrorDefinition's problem and declare it with WithErrors).");
                }
            }
        }

        // Spec 0035: every x-mcp mark must make a valid tool.
        violations.AddRange(Orvano.Wire.Mcp.McpTools.Lint(openApi));

        foreach (var reference in References(openApi).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (!Resolves(openApi, reference))
            {
                violations.Add($"{Owner(openApi, reference)}: refers to '{reference}', which does not exist.");
            }
        }

        return violations;
    }

    /// <summary>Every operation in the document, with its path and lowercase method.</summary>
    public static IEnumerable<(string Path, string Method, JsonObject Operation)> Operations(JsonObject openApi)
    {
        if (openApi["paths"] is not JsonObject paths)
        {
            yield break;
        }

        foreach (var (path, item) in paths)
        {
            if (item is not JsonObject pathItem)
            {
                continue;
            }

            foreach (var (method, operation) in pathItem)
            {
                if (operation is JsonObject op && method is "get" or "put" or "post" or "patch" or "delete" or "head" or "options" or "trace")
                {
                    yield return (path, method, op);
                }
            }
        }
    }

    private static IEnumerable<JsonNode?> Schemas(JsonNode? holder)
    {
        if (holder?["content"] is not JsonObject content)
        {
            yield break;
        }

        foreach (var (_, media) in content)
        {
            yield return media?["schema"];
        }
    }

    // A $ref, an array of a $ref, the free form schema, or (spec 0041) bytes: an inline binary string.
    private static bool IsNamed(JsonNode? schema) => schema switch
    {
        null => true,
        JsonObject o when o.Count == 0 => true,
        JsonObject o when o.Count == 2 && o["type"]?.GetValue<string>() == "string" && o["format"]?.GetValue<string>() == "binary" => true,
        JsonObject o when o.ContainsKey("$ref") => true,
        JsonObject o when o["items"] is JsonObject items && items.ContainsKey("$ref") => true,
        _ => false,
    };

    private static IEnumerable<string> References(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, value) in o)
                {
                    if (key == "$ref" && value is JsonValue v && v.TryGetValue<string>(out var reference))
                    {
                        yield return reference;
                    }
                    else
                    {
                        foreach (var inner in References(value))
                        {
                            yield return inner;
                        }
                    }
                }

                break;
            case JsonArray a:
                foreach (var item in a)
                {
                    foreach (var inner in References(item))
                    {
                        yield return inner;
                    }
                }

                break;
        }
    }

    private static bool Resolves(JsonObject openApi, string reference)
    {
        const string Prefix = "#/components/";
        if (!reference.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        JsonNode? current = openApi["components"];
        foreach (var part in reference[Prefix.Length..].Split('/'))
        {
            current = current is JsonObject o && o.TryGetPropertyValue(part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal), out var next) ? next : null;
            if (current is null)
            {
                return false;
            }
        }

        return true;
    }

    // The first operation that uses the reference, or the document when only a component does.
    private static string Owner(JsonObject openApi, string reference)
    {
        foreach (var (path, method, operation) in Operations(openApi))
        {
            if (References(operation).Contains(reference, StringComparer.Ordinal))
            {
                return $"{method.ToUpperInvariant()} {path}";
            }
        }

        return "The document";
    }
}
