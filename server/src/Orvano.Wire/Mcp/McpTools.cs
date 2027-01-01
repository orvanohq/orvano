using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Orvano.Wire.Mcp;

/// <summary>
/// One MCP tool, derived from the contract operation that carries <c>x-mcp</c> (spec 0035, "Input schema rule"). The server
/// lists and runs tools from these shapes; the CLI's local MCP server (feature 78) builds the same list from the same contract.
/// </summary>
/// <param name="Name">The tool name, such as <c>describe_schema</c>.</param>
/// <param name="Title">A short title for people.</param>
/// <param name="Description">What the tool does, written for a model.</param>
/// <param name="ReadOnly">The operation is a <c>GET</c>.</param>
/// <param name="Destructive">The operation can remove data.</param>
/// <param name="Idempotent">Calling it again with the same arguments changes nothing more.</param>
/// <param name="OperationId">The contract operation, such as <c>schema.get</c>.</param>
/// <param name="Method">The HTTP method, upper case.</param>
/// <param name="PathTemplate">The path with <c>{name}</c> placeholders, such as <c>/v1/db/{database}/tables/{table}/rows</c>.</param>
/// <param name="PathArguments">The arguments that fill the path placeholders.</param>
/// <param name="QueryArguments">The arguments sent as query parameters.</param>
/// <param name="BodyArguments">The arguments sent as properties of the JSON body.</param>
/// <param name="TakesBody">The operation has a JSON request body (sent as <c>{}</c> when no body argument is given).</param>
/// <param name="DryRun">The tool takes <c>dry_run</c>.</param>
/// <param name="IdempotencyKey">The tool takes <c>idempotency_key</c>.</param>
/// <param name="Scope">The scope an agent token needs (<c>none</c> for any live token), or null when the contract names none.</param>
/// <param name="InputSchema">The tool's <c>inputSchema</c>: a JSON Schema object with <c>additionalProperties: false</c>.</param>
public sealed record McpToolShape(
    string Name,
    string Title,
    string Description,
    bool ReadOnly,
    bool Destructive,
    bool Idempotent,
    string OperationId,
    string Method,
    string PathTemplate,
    IReadOnlyList<string> PathArguments,
    IReadOnlyList<string> QueryArguments,
    IReadOnlyList<string> BodyArguments,
    bool TakesBody,
    bool DryRun,
    bool IdempotencyKey,
    string? Scope,
    JsonObject InputSchema)
{
    /// <summary>Whether a token holding <paramref name="scopes"/> sees this tool in <c>tools/list</c> (AC-6): <c>admin</c> implies no other scope.</summary>
    public bool IsListedFor(IReadOnlyCollection<string> scopes)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        return Scope is null or McpTools.NoScope || scopes.Contains(Scope);
    }
}

/// <summary>
/// Builds the MCP tools from the contract's OpenAPI document (spec 0035, AC-4 and AC-5). Pure: it reads the document and
/// nothing else, so the server and the CLI derive identical tools from one contract.
/// </summary>
public static partial class McpTools
{
    /// <summary>The operation extension that makes an operation a tool.</summary>
    public const string Extension = "x-mcp";

    /// <summary>The argument that sends <c>Orvano-Dry-Run: true</c>.</summary>
    public const string DryRunArgument = "dry_run";

    /// <summary>The argument that sends <c>Idempotency-Key</c>.</summary>
    public const string IdempotencyKeyArgument = "idempotency_key";

    /// <summary>The scope value meaning "any live token".</summary>
    public const string NoScope = "none";

    /// <summary>The deepest <c>$ref</c> chain inlined into an input schema.</summary>
    public const int MaxRefDepth = 16;

    /// <summary>The longest title.</summary>
    public const int MaxTitleLength = 60;

    /// <summary>The shortest description.</summary>
    public const int MinDescriptionLength = 40;

    /// <summary>The longest description.</summary>
    public const int MaxDescriptionLength = 2000;

    private const string DryRunDescription = "true runs the call and rolls it back: you get the answer it would give, and nothing changes.";
    private const string IdempotencyKeyDescription = "Any unique text. Send the same value when you retry this exact call, so it runs at most once.";
    private static readonly string[] Methods = ["get", "post", "patch", "delete"];

    /// <summary>Whether a tool name follows <c>^[a-z][a-z0-9_]{2,63}$</c>.</summary>
    public static bool IsValidName(string? name) => name is not null && NameGrammar().IsMatch(name);

    /// <summary>
    /// Every tool in the document, ordered by name. Throws <see cref="InvalidOperationException"/> naming every problem
    /// <see cref="Lint"/> reports, so a bad mark can never reach a client.
    /// </summary>
    public static IReadOnlyList<McpToolShape> FromContract(JsonObject document)
    {
        var (tools, problems) = Read(document);
        if (problems.Count > 0)
        {
            throw new InvalidOperationException("The contract's x-mcp marks are invalid: " + string.Join(" ", problems));
        }

        return tools;
    }

    /// <summary>Every problem with the document's <c>x-mcp</c> marks, empty when there is none (spec 0035, AC-4).</summary>
    public static IReadOnlyList<string> Lint(JsonObject document) => Read(document).Problems;

    private static (IReadOnlyList<McpToolShape> Tools, IReadOnlyList<string> Problems) Read(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var tools = new List<McpToolShape>();
        var problems = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (document["paths"] is not JsonObject paths)
        {
            return (tools, problems);
        }

        foreach (var (path, item) in paths)
        {
            if (item is not JsonObject pathItem)
            {
                continue;
            }

            foreach (var method in Methods)
            {
                if (pathItem[method] is not JsonObject operation || operation[Extension] is not JsonObject mark)
                {
                    continue;
                }

                var where = $"{method.ToUpperInvariant()} {path}";
                var shape = ReadOne(document, path, method, pathItem, operation, mark, where, problems);
                if (shape is null)
                {
                    continue;
                }

                if (!names.Add(shape.Name))
                {
                    problems.Add($"{where}: the tool name {shape.Name} is used twice.");
                    continue;
                }

                tools.Add(shape);
            }
        }

        tools.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return (tools, problems);
    }

    private static McpToolShape? ReadOne(JsonObject document, string path, string method, JsonObject pathItem, JsonObject operation, JsonObject mark, string where,
        List<string> problems)
    {
        var before = problems.Count;
        var name = Text(mark, "tool");
        var title = Text(mark, "title");
        var description = Text(mark, "description");
        if (!IsValidName(name))
        {
            problems.Add($"{where}: the tool name must match ^[a-z][a-z0-9_]{{2,63}}$.");
        }

        if (string.IsNullOrWhiteSpace(title) || title.Length > MaxTitleLength)
        {
            problems.Add($"{where}: the tool title must have 1 to {MaxTitleLength} characters.");
        }

        if (description is null || description.Length < MinDescriptionLength || description.Length > MaxDescriptionLength)
        {
            problems.Add($"{where}: the tool description must have {MinDescriptionLength} to {MaxDescriptionLength} characters.");
        }

        var readOnly = method == "get";
        var destructive = mark["destructive"] is JsonValue d && d.TryGetValue(out bool isDestructive) && isDestructive;
        if (readOnly && destructive)
        {
            problems.Add($"{where}: a GET cannot be destructive.");
        }

        var scope = Text(operation, "x-orvano-agent-scope") ?? Text(operation, "x-orvano-scope");
        if (scope is null)
        {
            problems.Add($"{where}: a tool's operation must be open to agent tokens (x-orvano-agent-scope, or x-orvano-scope on a client or server operation).");
        }

        var sdk = operation["x-orvano-sdk"] as JsonObject;
        var withheld = mark["secret_withheld"] is JsonValue w && w.TryGetValue(out bool isWithheld) && isWithheld;
        if (sdk is not null && sdk["secret_response"] is JsonValue s && s.TryGetValue(out bool secret) && secret && !withheld)
        {
            problems.Add($"{where}: an operation with a secret response cannot be a tool unless it withholds the secret from agents (secret_withheld).");
        }

        var properties = new JsonObject();
        var required = new JsonArray();
        var pathArguments = new List<string>();
        var queryArguments = new List<string>();
        var bodyArguments = new List<string>();

        void Add(string argument, JsonNode schema, bool isRequired)
        {
            if (argument is DryRunArgument or IdempotencyKeyArgument)
            {
                problems.Add($"{where}: the input {argument} is a reserved name.");
                return;
            }

            if (properties.ContainsKey(argument))
            {
                problems.Add($"{where}: two inputs are named {argument}.");
                return;
            }

            properties[argument] = schema;
            if (isRequired)
            {
                required.Add((JsonNode)JsonValue.Create(argument));
            }
        }

        foreach (var parameter in Parameters(document, pathItem, operation))
        {
            var parameterName = Text(parameter, "name");
            var location = Text(parameter, "in");
            if (parameterName is null || location is not ("path" or "query"))
            {
                continue;
            }

            var schema = location == "path"
                ? new JsonObject { ["type"] = "string" }
                : Inline(document, parameter["schema"], where, 0, problems) as JsonObject ?? [];
            if (location == "query" && !IsScalar(schema))
            {
                problems.Add($"{where}: the query parameter {parameterName} must be a string, number, integer or boolean.");
            }

            if (Text(parameter, "description") is { } parameterDescription)
            {
                schema["description"] = parameterDescription;
            }

            var isRequired = location == "path" || (parameter["required"] is JsonValue r && r.TryGetValue(out bool req) && req);
            Add(parameterName, schema, isRequired);
            (location == "path" ? pathArguments : queryArguments).Add(parameterName);
        }

        var takesBody = false;
        if (operation["requestBody"]?["content"]?["application/json"]?["schema"] is { } bodySchema)
        {
            takesBody = true;
            if (Resolve(document, bodySchema, where, 0, problems) is JsonObject body && body["properties"] is JsonObject bodyProperties)
            {
                var bodyRequired = (body["required"] as JsonArray)?.OfType<JsonValue>().Select(v => v.GetValue<string>()).ToHashSet(StringComparer.Ordinal)
                    ?? new HashSet<string>(StringComparer.Ordinal);
                foreach (var (property, propertySchema) in bodyProperties)
                {
                    Add(property, Inline(document, propertySchema, where, 0, problems) ?? new JsonObject(), bodyRequired.Contains(property));
                    bodyArguments.Add(property);
                }
            }
            else
            {
                problems.Add($"{where}: a tool's request body must be a JSON object with properties.");
            }

            if (readOnly)
            {
                problems.Add($"{where}: a GET tool cannot take a request body.");
            }
        }

        var dryRun = sdk?["dry_run"] is JsonValue dr && dr.TryGetValue(out bool takesDryRun) && takesDryRun;
        var idempotencyKey = sdk?["idempotency_key"] is JsonValue ik && ik.TryGetValue(out bool takesKey) && takesKey;
        if (!readOnly && !dryRun)
        {
            problems.Add($"{where}: a tool that changes something must support dry run (x-orvano-sdk.dry_run).");
        }

        if (dryRun)
        {
            properties[DryRunArgument] = new JsonObject { ["type"] = "boolean", ["description"] = DryRunDescription };
        }

        if (idempotencyKey)
        {
            properties[IdempotencyKeyArgument] = new JsonObject
            {
                ["type"] = "string",
                ["minLength"] = 1,
                ["maxLength"] = 255,
                ["description"] = IdempotencyKeyDescription,
            };
        }

        if (problems.Count > before)
        {
            return null;
        }

        var input = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required.Count > 0)
        {
            input["required"] = required;
        }

        input["additionalProperties"] = false;
        return new McpToolShape(name!, title!, description!, readOnly, destructive, readOnly, Text(operation, "operationId") ?? "", method.ToUpperInvariant(), path,
            pathArguments, queryArguments, bodyArguments, takesBody, dryRun, idempotencyKey, scope, input);
    }

    /// <summary>The path item's parameters, then the operation's, each resolved through <c>$ref</c>.</summary>
    private static IEnumerable<JsonObject> Parameters(JsonObject document, JsonObject pathItem, JsonObject operation)
    {
        foreach (var list in (JsonArray?[])[pathItem["parameters"] as JsonArray, operation["parameters"] as JsonArray])
        {
            if (list is null)
            {
                continue;
            }

            foreach (var entry in list)
            {
                if (entry is JsonObject parameter && (Text(parameter, "$ref") is { } reference ? Lookup(document, reference) : parameter) is JsonObject resolved)
                {
                    yield return resolved;
                }
            }
        }
    }

    /// <summary>A copy of the schema with every <c>$ref</c> replaced by a copy of its target, at most <see cref="MaxRefDepth"/> deep.</summary>
    private static JsonNode? Inline(JsonObject document, JsonNode? schema, string where, int depth, List<string> problems)
    {
        switch (schema)
        {
            case null:
                return null;
            case JsonObject obj when Text(obj, "$ref") is { } reference:
                {
                    if (depth >= MaxRefDepth)
                    {
                        problems.Add($"{where}: the input schema nests $ref deeper than {MaxRefDepth}.");
                        return new JsonObject();
                    }

                    if (Lookup(document, reference) is not JsonObject target)
                    {
                        problems.Add($"{where}: the reference {reference} does not resolve.");
                        return new JsonObject();
                    }

                    // Keywords beside the $ref (a description, say) win over the target's, as OpenAPI 3.1 reads them.
                    var inlined = Inline(document, target, where, depth + 1, problems) as JsonObject ?? [];
                    foreach (var (key, value) in obj)
                    {
                        if (key != "$ref")
                        {
                            inlined[key] = Inline(document, value, where, depth, problems);
                        }
                    }

                    return inlined;
                }

            case JsonObject obj:
                {
                    var copy = new JsonObject();
                    foreach (var (key, value) in obj)
                    {
                        copy[key] = Inline(document, value, where, depth, problems);
                    }

                    return copy;
                }

            case JsonArray array:
                {
                    var copy = new JsonArray();
                    foreach (var item in array)
                    {
                        copy.Add(Inline(document, item, where, depth, problems));
                    }

                    return copy;
                }

            default:
                return schema.DeepClone();
        }
    }

    /// <summary>Whether a query parameter's schema is one scalar type, optionally nullable.</summary>
    private static bool IsScalar(JsonObject schema)
    {
        static bool Scalar(string? type) => type is "string" or "number" or "integer" or "boolean";
        return schema["type"] switch
        {
            JsonValue one when one.TryGetValue(out string? type) => Scalar(type),
            JsonArray many => many.OfType<JsonValue>().Select(v => v.TryGetValue(out string? t) ? t : null).Where(t => t != "null").ToList() is [var single] && Scalar(single),
            null => schema["enum"] is JsonArray values && values.All(v => v is JsonValue),
            _ => false,
        };
    }

    private static JsonNode? Resolve(JsonObject document, JsonNode schema, string where, int depth, List<string> problems) =>
        schema is JsonObject obj && Text(obj, "$ref") is { } reference
            ? depth >= MaxRefDepth ? null : Lookup(document, reference) is { } target ? Resolve(document, target, where, depth + 1, problems) : null
            : schema;

    /// <summary>A local JSON pointer such as <c>#/components/schemas/Foo</c>, or null.</summary>
    private static JsonNode? Lookup(JsonObject document, string reference)
    {
        if (!reference.StartsWith("#/", StringComparison.Ordinal))
        {
            return null;
        }

        JsonNode? node = document;
        foreach (var segment in reference[2..].Split('/'))
        {
            node = (node as JsonObject)?[segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)];
            if (node is null)
            {
                return null;
            }
        }

        return node;
    }

    private static string? Text(JsonObject obj, string property) =>
        obj[property] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    [GeneratedRegex("^[a-z][a-z0-9_]{2,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NameGrammar();
}
