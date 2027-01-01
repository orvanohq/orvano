using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;

namespace Orvano.SdkGen.Contract;

/// <summary>The outcome of reading the contract: the records, or every problem found.</summary>
internal sealed record ContractReadResult(ContractSet? Contract, IReadOnlyList<ContractProblem> Problems);

/// <summary>
/// The strict reader of spec 0015 ("What the reader accepts"). Every key of an object it visits must be listed for its
/// place; anything else is a problem. Problems are collected, never thrown, so one run lists them all.
/// </summary>
internal sealed partial class ContractReader
{
    public const string OpenApiFile = "openapi.json";
    public const string EventsFile = "events.yaml";
    public const string ErrorsFile = "errors.yaml";

    private const string SchemaPrefix = "#/components/schemas/";
    private const string ParameterPrefix = "#/components/parameters/";
    private const string ResponsePrefix = "#/components/responses/";
    private const string FormMedia = "multipart/form-data";
    private const string BinaryMedia = "application/octet-stream";

    /// <summary>The fixed parameters that never become part of a method (spec 0015, "Names the generator relies on").</summary>
    public const string IdempotencyKeyParameter = "IdempotencyKey";
    public const string DryRunParameter = "DryRun";
    public const string CsrfParameter = "Csrf";
    public const string ProjectParameter = "Project";
    public const string ProjectOptionalParameter = "ProjectOptional";
    public const string CursorParameter = "Cursor";
    public const string LimitParameter = "Limit";
    public const string ProjectIdSchema = "ProjectId";
    public const string DryRunResultSchema = "DryRunResult";

    private static readonly HashSet<string> FixedParameters = [IdempotencyKeyParameter, DryRunParameter, CsrfParameter, ProjectParameter, ProjectOptionalParameter];
    private static readonly HashSet<string> HttpMethods = ["get", "post", "put", "patch", "delete"];
    private static readonly HashSet<string> DocumentKeys = ["openapi", "info", "servers", "paths", "components", "tags"];
    private static readonly HashSet<string> ComponentKeys = ["schemas", "parameters", "headers", "responses", "securitySchemes"];
    private static readonly HashSet<string> OperationKeys =
    [
        "operationId", "summary", "description", "tags", "x-orvano-sdk", "x-orvano-errors", "x-orvano-role", "x-orvano-scope", "x-orvano-agent-scope", "x-mcp",
        "x-orvano-websocket", "x-orvano-url", "x-orvano-tus", "security", "parameters", "requestBody", "responses",
    ];

    private static readonly HashSet<string> HintKeys = ["group", "method", "surface", "pagination", "idempotency_key", "dry_run", "secret_response"];
    private static readonly HashSet<string> ParameterKeys = ["name", "in", "required", "description", "schema"];
    private static readonly HashSet<string> RequestBodyKeys = ["required", "description", "content"];
    private static readonly HashSet<string> ResponseKeys = ["description", "headers", "content"];

    private static readonly HashSet<string> Annotations =
    [
        "description", "format", "pattern", "minimum", "maximum", "minLength", "maxLength", "minItems", "maxItems",
        "default", "writeOnly", "readOnly", "const",
    ];

    private static readonly HashSet<string> ObjectKeys = [.. Annotations, "type", "properties", "required", "additionalProperties"];
    private static readonly HashSet<string> PropertyKeys = [.. Annotations, "$ref", "type", "oneOf", "items", "enum"];
    private static readonly HashSet<string> CatalogSchemaKeys = [.. ObjectKeys, "$ref", "oneOf", "items", "enum"];
    private static readonly HashSet<string> ScalarTypes = ["string", "integer", "number", "boolean"];

    private readonly List<ContractProblem> _problems = [];
    private readonly string _openApi;
    private readonly string _events;
    private readonly string _errors;

    private JsonObject _schemaComponents = [];
    private JsonObject _parameterComponents = [];
    private JsonObject _responseComponents = [];

    private readonly Dictionary<string, SchemaRecord> _schemas = new(StringComparer.Ordinal);
    private readonly HashSet<string> _queued = new(StringComparer.Ordinal);
    private readonly Queue<(string Name, string RefPointer)> _pending = new();
    private readonly List<(string Name, Func<SchemaRecord, bool> Expect, string Pointer, string Message)> _expectations = [];
    private readonly Dictionary<string, (string? Fixed, ParameterRecord? Parameter)> _componentParameters = new(StringComparer.Ordinal);
    private readonly HashSet<string> _errorCodes = new(StringComparer.Ordinal);
    private readonly List<(string Name, List<string> Json, string Pointer)> _forms = [];
    private readonly HashSet<string> _jsonUses = new(StringComparer.Ordinal);

    private ContractReader(string displayFolder)
    {
        _openApi = displayFolder + "/" + OpenApiFile;
        _events = displayFolder + "/" + EventsFile;
        _errors = displayFolder + "/" + ErrorsFile;
    }

    /// <summary>Whether the folder holds the three contract files.</summary>
    public static bool Exists(string folder) =>
        File.Exists(Path.Combine(folder, OpenApiFile))
        && File.Exists(Path.Combine(folder, EventsFile))
        && File.Exists(Path.Combine(folder, ErrorsFile));

    /// <summary>Reads the three files of a contract folder. <paramref name="displayFolder"/> names it in problems.</summary>
    public static ContractReadResult Read(string folder, string displayFolder) =>
        Read(
            File.ReadAllText(Path.Combine(folder, OpenApiFile)),
            File.ReadAllText(Path.Combine(folder, EventsFile)),
            File.ReadAllText(Path.Combine(folder, ErrorsFile)),
            displayFolder);

    /// <summary>Reads the three documents as text. Used by the tests with small inline documents.</summary>
    public static ContractReadResult Read(string openApi, string events, string errors, string displayFolder = "contract")
    {
        var reader = new ContractReader(displayFolder);
        return reader.ReadAll(openApi, events, errors);
    }

    private ContractReadResult ReadAll(string openApiText, string eventsText, string errorsText)
    {
        var errors = ReadErrors(errorsText);
        var events = ReadEvents(eventsText);

        JsonNode? document;
        try
        {
            document = JsonNode.Parse(openApiText, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = false });
        }
        catch (JsonException e)
        {
            Problem(_openApi, "", $"Not valid JSON: {e.Message}");
            return new ContractReadResult(null, _problems);
        }

        var operations = ReadDocument(document);
        if (_problems.Count > 0)
        {
            return new ContractReadResult(null, _problems);
        }

        return new ContractReadResult(new ContractSet(operations, _schemas, errors, events, document!.AsObject()), _problems);
    }

    // ---- errors.yaml and events.yaml (AC-15) ----

    private List<ErrorRecord> ReadErrors(string text)
    {
        var result = new List<ErrorRecord>();
        var root = ParseYaml(text, _errors);
        if (root is null)
        {
            return result;
        }

        CheckKeys(_errors, root, "", ["version", "type_base", "problem", "errors"], "the error catalog");
        CheckVersion(_errors, root);
        if (root["problem"] is { } problem)
        {
            CheckCatalogSchema(_errors, problem, "/problem");
        }

        if (root["errors"] is not JsonArray list)
        {
            Problem(_errors, "/errors", "The catalog needs an errors list.");
            return result;
        }

        for (var i = 0; i < list.Count; i++)
        {
            var pointer = $"/errors/{i}";
            if (list[i] is not JsonObject entry)
            {
                Problem(_errors, pointer, "An error must be an object.");
                continue;
            }

            CheckKeys(_errors, entry, pointer, ["code", "status", "title", "description", "default_hint", "docs_path", "type"], "an error");
            var code = RequiredString(_errors, entry, pointer, "code");
            var title = RequiredString(_errors, entry, pointer, "title");
            RequiredString(_errors, entry, pointer, "docs_path");
            var status = entry["status"] is JsonValue s && s.TryGetValue<long>(out var n) ? (int)n : (int?)null;
            if (status is null)
            {
                Problem(_errors, pointer + "/status", "An error needs a status number.");
            }

            if (code is null)
            {
                continue;
            }

            if (!_errorCodes.Add(code))
            {
                Problem(_errors, pointer + "/code", $"The code {code} appears twice.");
                continue;
            }

            result.Add(new ErrorRecord(code, status ?? 0, title ?? ""));
        }

        return result;
    }

    private List<EventRecord> ReadEvents(string text)
    {
        var result = new List<EventRecord>();
        var root = ParseYaml(text, _events);
        if (root is null)
        {
            return result;
        }

        CheckKeys(_events, root, "", ["version", "envelope", "events"], "the event catalog");
        CheckVersion(_events, root);
        if (root["envelope"] is { } envelope)
        {
            CheckCatalogSchema(_events, envelope, "/envelope");
        }

        if (root["events"] is not JsonArray list)
        {
            Problem(_events, "/events", "The catalog needs an events list.");
            return result;
        }

        var types = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < list.Count; i++)
        {
            var pointer = $"/events/{i}";
            if (list[i] is not JsonObject entry)
            {
                Problem(_events, pointer, "An event must be an object.");
                continue;
            }

            CheckKeys(_events, entry, pointer, ["type", "summary", "description", "resource", "payload"], "an event");
            var type = RequiredString(_events, entry, pointer, "type");
            if (entry["payload"] is { } payload)
            {
                CheckCatalogSchema(_events, payload, pointer + "/payload");
            }
            else
            {
                Problem(_events, pointer + "/payload", "An event needs a payload schema.");
            }

            if (type is null)
            {
                continue;
            }

            if (!types.Add(type))
            {
                Problem(_events, pointer + "/type", $"The event type {type} appears twice.");
                continue;
            }

            string? Line(string key) => entry[key]?.GetValueKind() == JsonValueKind.String ? (string?)entry[key] : null;
            var fields = (entry["payload"] as JsonObject)?["properties"] as JsonObject ?? [];
            result.Add(new EventRecord(type, Line("summary"), Line("description"), Line("resource"), [.. fields.Select(f => f.Key)]));
        }

        return result;
    }

    private JsonObject? ParseYaml(string text, string file)
    {
        try
        {
            if (YamlToJson.Parse(text) is JsonObject root)
            {
                return root;
            }

            Problem(file, "", "The catalog must be a mapping.");
        }
        catch (YamlException e)
        {
            Problem(file, "", $"Not valid YAML: {e.Message}");
        }

        return null;
    }

    private void CheckVersion(string file, JsonObject root)
    {
        if (root["version"] is not JsonValue v || !v.TryGetValue<long>(out var version) || version != 1)
        {
            Problem(file, "/version", "version must be 1.");
        }
    }

    private void CheckCatalogSchema(string file, JsonNode node, string pointer)
    {
        if (node is not JsonObject schema)
        {
            Problem(file, pointer, "A schema must be an object.");
            return;
        }

        CheckKeys(file, schema, pointer, CatalogSchemaKeys, "a catalog schema");
        if (schema["properties"] is JsonObject properties)
        {
            foreach (var (name, child) in properties)
            {
                if (child is null)
                {
                    Problem(file, Pointer(pointer, "properties", name), "A property schema cannot be null.");
                    continue;
                }

                CheckCatalogSchema(file, child, Pointer(pointer, "properties", name));
            }
        }

        if (schema["items"] is { } items)
        {
            CheckCatalogSchema(file, items, Pointer(pointer, "items"));
        }

        if (schema["oneOf"] is JsonArray choices)
        {
            for (var i = 0; i < choices.Count; i++)
            {
                if (choices[i] is { } choice)
                {
                    CheckCatalogSchema(file, choice, Pointer(pointer, "oneOf", i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }
            }
        }
    }

    // ---- openapi.json ----

    private List<OperationRecord> ReadDocument(JsonNode? node)
    {
        var operations = new List<OperationRecord>();
        if (node is not JsonObject document)
        {
            Problem(_openApi, "", "The document must be an object.");
            return operations;
        }

        CheckKeys(_openApi, document, "", DocumentKeys, "the document");
        if (document["openapi"] is not JsonValue version || version.GetValueKind() != JsonValueKind.String || !((string)version!).StartsWith("3.1.", StringComparison.Ordinal))
        {
            Problem(_openApi, "/openapi", "openapi must be 3.1.x.");
        }

        if (document["components"] is JsonObject components)
        {
            CheckKeys(_openApi, components, "/components", ComponentKeys, "components");
            _schemaComponents = components["schemas"] as JsonObject ?? [];
            _parameterComponents = components["parameters"] as JsonObject ?? [];
            _responseComponents = components["responses"] as JsonObject ?? [];
        }

        if (document["paths"] is not JsonObject paths)
        {
            Problem(_openApi, "/paths", "The document needs paths.");
            return operations;
        }

        var drafts = new List<OperationRecord>();
        foreach (var (path, itemNode) in paths)
        {
            var itemPointer = Pointer("/paths", path);
            if (itemNode is not JsonObject item)
            {
                Problem(_openApi, itemPointer, "A path item must be an object.");
                continue;
            }

            foreach (var (key, operationNode) in item)
            {
                var pointer = Pointer(itemPointer, key);
                if (key == "parameters")
                {
                    Problem(_openApi, pointer, "Path level parameters are not supported. Put them on each operation.");
                    continue;
                }

                // A tus HEAD (spec 0045) is the one other method, and only on an operation the reader skips.
                var tusHead = key == "head" && operationNode is JsonObject headOperation && headOperation["x-orvano-tus"] is not null;
                if (!HttpMethods.Contains(key) && !tusHead)
                {
                    Problem(_openApi, pointer, $"{key} is not accepted in a path item.");
                    continue;
                }

                if (operationNode is not JsonObject operation)
                {
                    Problem(_openApi, pointer, "An operation must be an object.");
                    continue;
                }

                if (ReadOperation(path, key, operation, pointer) is { } draft)
                {
                    drafts.Add(draft with { Position = drafts.Count });
                }
            }
        }

        if (drafts.Any(o => o.DryRun))
        {
            Expect(DryRunResultSchema, "/components/schemas", IsDryRunResult,
                $"{DryRunResultSchema} must be an object with dry_run, status, result ({{}}) and effects.");
        }

        if (drafts.Any(o => o.ProjectScope != ProjectScope.None))
        {
            Expect(ProjectIdSchema, "/components/schemas", s => s is StringSchema, $"{ProjectIdSchema} must be a string schema.");
        }

        ProcessPending();
        CheckExpectations();
        CheckForms();

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var draft in drafts)
        {
            if (!ids.Add(draft.Id))
            {
                Problem(_openApi, draft.Pointer + "/operationId", $"The operation ID {draft.Id} appears twice.");
                continue;
            }

            operations.Add(draft.Cursor ? ResolvePage(draft) : draft);
        }

        return operations;
    }

    private OperationRecord? ReadOperation(string path, string httpMethod, JsonObject operation, string pointer)
    {
        var before = _problems.Count;
        CheckKeys(_openApi, operation, pointer, OperationKeys, "an operation");

        var id = OptionalString(_openApi, operation, pointer, "operationId");
        if (id is null)
        {
            Problem(_openApi, pointer + "/operationId", "An operation needs an operationId.");
        }

        // A WebSocket upgrade (spec 0042) answers 101 and then speaks its own protocol: no SDK method wraps it.
        if (operation["x-orvano-websocket"] is { } websocket)
        {
            if (websocket is not JsonValue flag || !flag.TryGetValue<bool>(out var on) || !on)
            {
                Problem(_openApi, pointer + "/x-orvano-websocket", "x-orvano-websocket must be true when present.");
            }

            return null;
        }

        // A link a browser opens by its address (spec 0043: file.serve): the SDKs build the address, no method fetches it.
        if (operation["x-orvano-url"] is { } link)
        {
            if (link is not JsonValue flag || !flag.TryGetValue<bool>(out var on) || !on)
            {
                Problem(_openApi, pointer + "/x-orvano-url", "x-orvano-url must be true when present.");
            }

            return null;
        }

        // A tus 1.0.0 operation (spec 0045: upload.create, head, append, cancel) speaks headers and raw bytes: the SDKs'
        // hand written resumable sender calls it, so no generated method does.
        if (operation["x-orvano-tus"] is { } tus)
        {
            if (tus is not JsonValue flag || !flag.TryGetValue<bool>(out var on) || !on)
            {
                Problem(_openApi, pointer + "/x-orvano-tus", "x-orvano-tus must be true when present.");
            }

            return null;
        }

        if (operation["x-orvano-sdk"] is not JsonObject hint)
        {
            Problem(_openApi, pointer + "/x-orvano-sdk", "The operation has no x-orvano-sdk hint.");
            return null;
        }

        var hintPointer = pointer + "/x-orvano-sdk";
        CheckKeys(_openApi, hint, hintPointer, HintKeys, "x-orvano-sdk");
        var group = HintName(hint, hintPointer, "group");
        var method = HintName(hint, hintPointer, "method");
        var surface = OptionalString(_openApi, hint, hintPointer, "surface") switch
        {
            "client" => Surface.Client,
            "server" => Surface.Server,
            "management" => Surface.Management,
            var other => BadHint<Surface>(hintPointer, "surface", other, "client, server or management"),
        };
        var cursor = OptionalString(_openApi, hint, hintPointer, "pagination") switch
        {
            "none" => false,
            "cursor" => true,
            var other => BadHint<bool>(hintPointer, "pagination", other, "none or cursor"),
        };
        var idempotency = HintBool(hint, hintPointer, "idempotency_key");
        var dryRun = HintBool(hint, hintPointer, "dry_run");
        var secret = HintBool(hint, hintPointer, "secret_response");

        if (id is not null && group is not null && method is not null && id != $"{group}.{method}")
        {
            Problem(_openApi, pointer + "/operationId", $"The operation ID {id} must be {group}.{method}, the group and method of its hint.");
        }

        var errors = new List<string>();
        if (operation["x-orvano-errors"] is { } errorNode)
        {
            if (errorNode is JsonArray errorList)
            {
                for (var i = 0; i < errorList.Count; i++)
                {
                    var codePointer = Pointer(pointer, "x-orvano-errors", Index(i));
                    if (errorList[i] is JsonValue v && v.GetValueKind() == JsonValueKind.String)
                    {
                        var code = (string)v!;
                        if (!_errorCodes.Contains(code))
                        {
                            Problem(_openApi, codePointer, $"The error code {code} is not in {ErrorsFile}.");
                        }

                        errors.Add(code);
                    }
                    else
                    {
                        Problem(_openApi, codePointer, "An error code must be a string.");
                    }
                }
            }
            else
            {
                Problem(_openApi, pointer + "/x-orvano-errors", "x-orvano-errors must be a list of codes.");
            }
        }

        var authenticated = false;
        if (operation["security"] is { } security)
        {
            if (security is JsonArray requirements)
            {
                authenticated = requirements.Count > 0;
            }
            else
            {
                Problem(_openApi, pointer + "/security", "security must be a list.");
            }
        }

        var parameters = new List<ParameterRecord>();
        var fixedNames = new HashSet<string>(StringComparer.Ordinal);
        var cursorParameter = false;
        if (operation["parameters"] is { } parameterNode)
        {
            if (parameterNode is JsonArray list)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    var (fixedName, parameter, isCursor) = ReadParameter(list[i], Pointer(pointer, "parameters", Index(i)));
                    cursorParameter |= isCursor;
                    if (fixedName is not null)
                    {
                        fixedNames.Add(fixedName);
                    }

                    if (parameter is not null)
                    {
                        if (parameters.Any(p => p.Name == parameter.Name && p.Location == parameter.Location))
                        {
                            Problem(_openApi, parameter.Pointer, $"The parameter {parameter.Name} appears twice.");
                            continue;
                        }

                        parameters.Add(parameter);
                    }
                }
            }
            else
            {
                Problem(_openApi, pointer + "/parameters", "parameters must be a list.");
            }
        }

        CheckPathParameters(path, parameters, pointer);

        if (dryRun != fixedNames.Contains(DryRunParameter))
        {
            Problem(_openApi, hintPointer + "/dry_run", dryRun
                ? "dry_run is true, but the operation does not take the DryRun parameter."
                : "dry_run is false, but the operation takes the DryRun parameter.");
        }

        if (idempotency != fixedNames.Contains(IdempotencyKeyParameter))
        {
            Problem(_openApi, hintPointer + "/idempotency_key", idempotency
                ? "idempotency_key is true, but the operation does not take the IdempotencyKey parameter."
                : "idempotency_key is false, but the operation takes the IdempotencyKey parameter.");
        }

        if (cursor != cursorParameter)
        {
            Problem(_openApi, hintPointer + "/pagination", cursor
                ? "pagination is cursor, but the operation does not take the Cursor parameter."
                : "pagination is none, but the operation takes the Cursor parameter.");
        }

        if (fixedNames.Contains(ProjectParameter) && fixedNames.Contains(ProjectOptionalParameter))
        {
            Problem(_openApi, pointer + "/parameters", "An operation takes Project or ProjectOptional, not both.");
        }

        var (bodySchema, bodyKind, bodyRequired) = ReadRequestBody(operation["requestBody"], pointer + "/requestBody");
        var response = ReadResponses(operation["responses"], pointer + "/responses");
        if (response?.Kind == ResponseKind.Binary && (httpMethod != "get" || dryRun || cursor))
        {
            // A download only reads: a dry run, a page or a change would need a JSON answer (spec 0041).
            Problem(_openApi, pointer + "/responses/200", "A binary answer belongs to a GET with no dry run and no pagination.");
        }

        if (_problems.Count > before || id is null || group is null || method is null || response is null)
        {
            return null;
        }

        return new OperationRecord
        {
            Id = id,
            Group = group,
            Method = method,
            Surface = surface,
            Cursor = cursor,
            IdempotencyKey = idempotency,
            DryRun = dryRun,
            SecretResponse = secret,
            HttpMethod = httpMethod.ToUpperInvariant(),
            Path = path,
            Summary = OptionalString(_openApi, operation, pointer, "summary") ?? "",
            Description = OptionalString(_openApi, operation, pointer, "description"),
            Role = OptionalString(_openApi, operation, pointer, "x-orvano-role"),
            Scope = OptionalString(_openApi, operation, pointer, "x-orvano-scope"),
            Errors = errors,
            Authenticated = authenticated,
            ProjectScope = fixedNames.Contains(ProjectParameter) ? ProjectScope.Required
                : fixedNames.Contains(ProjectOptionalParameter) ? ProjectScope.Optional
                : ProjectScope.None,
            Parameters = parameters,
            BodySchema = bodySchema,
            BodyKind = bodyKind,
            BodyRequired = bodyRequired,
            Response = response,
            Pointer = pointer,
        };
    }

    private void CheckPathParameters(string path, List<ParameterRecord> parameters, string pointer)
    {
        var inPath = PathPart().Matches(path).Select(m => m.Groups[1].Value).ToList();
        foreach (var name in inPath.Where(n => !parameters.Any(p => p.Location == ParameterLocation.Path && p.Name == n)))
        {
            Problem(_openApi, pointer + "/parameters", $"The path names {{{name}}}, but no path parameter {name} exists.");
        }

        foreach (var parameter in parameters.Where(p => p.Location == ParameterLocation.Path && !inPath.Contains(p.Name)))
        {
            Problem(_openApi, parameter.Pointer, $"The path parameter {parameter.Name} is not in the path {path}.");
        }
    }

    private (string? Fixed, ParameterRecord? Parameter, bool IsCursor) ReadParameter(JsonNode? node, string pointer)
    {
        if (node is not JsonObject parameter)
        {
            Problem(_openApi, pointer, "A parameter must be an object.");
            return (null, null, false);
        }

        if (parameter["$ref"] is not { } reference)
        {
            return (null, ReadParameterObject(parameter, pointer), false);
        }

        CheckKeys(_openApi, parameter, pointer, ["$ref"], "a parameter reference");
        var target = reference.GetValueKind() == JsonValueKind.String ? (string)reference! : "";
        if (!target.StartsWith(ParameterPrefix, StringComparison.Ordinal))
        {
            Problem(_openApi, pointer + "/$ref", $"A parameter $ref must point under {ParameterPrefix}.");
            return (null, null, false);
        }

        var name = target[ParameterPrefix.Length..];
        if (!_componentParameters.TryGetValue(name, out var read))
        {
            var componentPointer = Pointer("/components/parameters", name);
            if (_parameterComponents[name] is JsonObject component)
            {
                var record = ReadParameterObject(component, componentPointer);
                read = FixedParameters.Contains(name) ? (name, null) : (null, record);
            }
            else
            {
                Problem(_openApi, pointer + "/$ref", $"$ref {target} does not resolve.");
                read = (null, null);
            }

            _componentParameters[name] = read;
        }

        return (read.Fixed, read.Parameter, name == CursorParameter);
    }

    private ParameterRecord? ReadParameterObject(JsonObject parameter, string pointer)
    {
        CheckKeys(_openApi, parameter, pointer, ParameterKeys, "a parameter");
        var name = OptionalString(_openApi, parameter, pointer, "name");
        var location = OptionalString(_openApi, parameter, pointer, "in") switch
        {
            "path" => ParameterLocation.Path,
            "query" => ParameterLocation.Query,
            "header" => ParameterLocation.Header,
            _ => (ParameterLocation?)null,
        };
        if (name is null)
        {
            Problem(_openApi, pointer + "/name", "A parameter needs a name.");
        }

        if (location is null)
        {
            Problem(_openApi, pointer + "/in", "in must be path, query or header.");
        }

        var required = parameter["required"] is JsonValue r && r.GetValueKind() == JsonValueKind.True;
        if (location == ParameterLocation.Path && !required)
        {
            Problem(_openApi, pointer + "/required", "A path parameter must be required.");
        }

        TypeRef? type = null;
        if (parameter["schema"] is JsonObject schema)
        {
            type = ReadParameterSchema(schema, pointer + "/schema");
        }
        else
        {
            Problem(_openApi, pointer + "/schema", "A parameter needs a schema.");
        }

        return name is null || location is null || type is null
            ? null
            : new ParameterRecord(name, location.Value, required, OptionalString(_openApi, parameter, pointer, "description"), type, pointer);
    }

    private TypeRef? ReadParameterSchema(JsonObject schema, string pointer)
    {
        if (schema["$ref"] is not null)
        {
            CheckKeys(_openApi, schema, pointer, [.. Annotations, "$ref"], "a parameter schema");
            var name = SchemaReference(schema, pointer);
            if (name is null)
            {
                return null;
            }

            Expect(name, pointer + "/$ref", s => s is StringSchema or EnumSchema, $"A parameter $ref must point to a string schema, and {name} is not one.");
            return new NamedType(name);
        }

        CheckKeys(_openApi, schema, pointer, [.. Annotations, "type", "enum"], "a parameter schema");
        if (schema["enum"] is { } values)
        {
            if (schema["type"] is { } t && (t.GetValueKind() != JsonValueKind.String || (string)t! != "string"))
            {
                Problem(_openApi, pointer + "/type", "An enum must be a string enum.");
            }

            return ReadEnumValues(values, pointer + "/enum") is { } list ? new InlineEnumType(list) : null;
        }

        var type = schema["type"]?.GetValueKind() == JsonValueKind.String ? (string)schema["type"]! : null;
        if (type is "array" or "object")
        {
            Problem(_openApi, pointer + "/type", $"An {type} in a parameter is not supported.");
            return null;
        }

        if (type is null || !ScalarTypes.Contains(type))
        {
            Problem(_openApi, pointer + "/type", "A parameter schema must be a string, integer, number or boolean.");
            return null;
        }

        return Scalar(type, schema);
    }

    private (string? Schema, BodyKind Kind, bool Required) ReadRequestBody(JsonNode? node, string pointer)
    {
        if (node is null)
        {
            return (null, BodyKind.Json, false);
        }

        if (node is not JsonObject body)
        {
            Problem(_openApi, pointer, "requestBody must be an object.");
            return (null, BodyKind.Json, false);
        }

        CheckKeys(_openApi, body, pointer, RequestBodyKeys, "a request body");
        var required = body["required"] is JsonValue r && r.GetValueKind() == JsonValueKind.True;
        if (body["content"] is not JsonObject content)
        {
            Problem(_openApi, pointer + "/content", "A request body needs content.");
            return (null, BodyKind.Json, false);
        }

        CheckKeys(_openApi, content, pointer + "/content", ["application/json", "application/merge-patch+json", FormMedia], "request body content");
        if (content[FormMedia] is JsonObject form)
        {
            if (content.Count != 1)
            {
                Problem(_openApi, pointer + "/content", $"A {FormMedia} body is the only content of its request body.");
                return (null, BodyKind.Json, false);
            }

            return (ReadFormBody(form, Pointer(pointer, "content", FormMedia)), BodyKind.Form, required);
        }

        if (content["application/json"] is not JsonObject media)
        {
            Problem(_openApi, pointer + "/content", "A request body needs application/json content.");
            return (null, BodyKind.Json, false);
        }

        var mediaPointer = Pointer(pointer, "content", "application/json");
        CheckKeys(_openApi, media, mediaPointer, ["schema"], "a media type");
        if (media["schema"] is not JsonObject schema || schema["$ref"] is null)
        {
            Problem(_openApi, mediaPointer + "/schema", "A body that is not a $ref is not supported.");
            return (null, BodyKind.Json, false);
        }

        CheckKeys(_openApi, schema, mediaPointer + "/schema", ["$ref"], "a body schema");
        var name = SchemaReference(schema, mediaPointer + "/schema");
        if (name is not null)
        {
            _jsonUses.Add(name);
            Expect(name, mediaPointer + "/schema/$ref", s => s is ObjectSchema or MapSchema, $"A body $ref must point to an object or free form object schema, and {name} is not one.");
        }

        return (name, BodyKind.Json, required);
    }

    // Spec 0041: a multipart form body. Its schema is checked once every schema is read (CheckForms).
    private string? ReadFormBody(JsonObject media, string pointer)
    {
        CheckKeys(_openApi, media, pointer, ["schema", "encoding"], "a form media type");
        if (media["schema"] is not JsonObject schema || schema["$ref"] is null)
        {
            Problem(_openApi, pointer + "/schema", "A form body must be a $ref.");
            return null;
        }

        CheckKeys(_openApi, schema, pointer + "/schema", ["$ref"], "a body schema");
        var name = SchemaReference(schema, pointer + "/schema");
        if (name is null)
        {
            return null;
        }

        var json = new List<string>();
        if (media["encoding"] is { } encodingNode)
        {
            if (encodingNode is not JsonObject encoding)
            {
                Problem(_openApi, pointer + "/encoding", "encoding must be an object.");
                return null;
            }

            foreach (var (property, value) in encoding)
            {
                var entryPointer = Pointer(pointer, "encoding", property);
                if (value is not JsonObject entry)
                {
                    Problem(_openApi, entryPointer, "An encoding entry must be an object.");
                    continue;
                }

                CheckKeys(_openApi, entry, entryPointer, ["contentType"], "an encoding entry");
                if (entry["contentType"]?.GetValueKind() != JsonValueKind.String || (string)entry["contentType"]! != "application/json")
                {
                    Problem(_openApi, entryPointer + "/contentType", "contentType must be application/json.");
                    continue;
                }

                json.Add(property);
            }
        }

        _forms.Add((name, json, pointer));
        return name;
    }

    // A form schema: exactly one required binary property (the file), the others text (a string, or a $ref to a string
    // or string enum schema) or JSON (a $ref to an object or map schema), never null; encoding names exactly the JSON
    // ones. A binary property lives only in a form schema, and a form schema only in form bodies.
    private void CheckForms()
    {
        var formNames = _forms.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, json, pointer) in _forms)
        {
            if (!_schemas.TryGetValue(name, out var schema))
            {
                continue;
            }

            var schemaPointer = Pointer("/components/schemas", name);
            if (schema is not ObjectSchema form)
            {
                Problem(_openApi, pointer + "/schema/$ref", $"A form body $ref must point to an object schema, and {name} is not one.");
                continue;
            }

            var binaries = form.Properties.Where(p => p.Type is BinaryType).ToList();
            if (binaries.Count != 1 || !binaries[0].Required)
            {
                Problem(_openApi, schemaPointer, "A form schema has exactly one binary property, and it is required.");
            }

            var expectedJson = new List<string>();
            foreach (var property in form.Properties.Where(p => p.Type is not BinaryType))
            {
                var propertyPointer = Pointer(schemaPointer, "properties", property.WireName);
                switch (property.Type)
                {
                    case ScalarType { Kind: ScalarKind.String }:
                        break;
                    case NamedType { SchemaName: var target } when _schemas.GetValueOrDefault(target) is StringSchema or EnumSchema:
                        break;
                    case NamedType { SchemaName: var target } when _schemas.GetValueOrDefault(target) is ObjectSchema or MapSchema:
                        expectedJson.Add(property.WireName);
                        break;
                    default:
                        Problem(_openApi, propertyPointer, "A form property is binary, a string, or a $ref to a string, enum, object or map schema, and never null.");
                        break;
                }
            }

            foreach (var extra in json.Except(expectedJson, StringComparer.Ordinal))
            {
                Problem(_openApi, Pointer(pointer, "encoding", extra), $"{extra} is not an object or map property of {name}.");
            }

            foreach (var missing in expectedJson.Except(json, StringComparer.Ordinal))
            {
                Problem(_openApi, pointer + "/encoding", $"The object property {missing} of {name} needs an encoding of application/json.");
            }

            if (_jsonUses.Contains(name))
            {
                Problem(_openApi, schemaPointer, $"The form schema {name} is also used as JSON.");
            }
        }

        foreach (var (name, schema) in _schemas)
        {
            if (schema is not ObjectSchema o)
            {
                continue;
            }

            foreach (var property in o.Properties)
            {
                if (property.Type is NamedType { SchemaName: var target } && formNames.Contains(target)
                    || property.Type is NullableType { Inner: NamedType { SchemaName: var nullableTarget } } && formNames.Contains(nullableTarget))
                {
                    Problem(_openApi, Pointer("/components/schemas", name, "properties", property.WireName), "A form schema is used only as a form body.");
                }

                if (!formNames.Contains(name) && ContainsBinary(property.Type))
                {
                    Problem(_openApi, Pointer("/components/schemas", name, "properties", property.WireName), "A binary property is accepted only in a form body schema.");
                }
            }
        }
    }

    private static bool ContainsBinary(TypeRef type) => type switch
    {
        BinaryType => true,
        ArrayType a => ContainsBinary(a.Item),
        NullableType n => ContainsBinary(n.Inner),
        _ => false,
    };

    private ResponseShape? ReadResponses(JsonNode? node, string pointer)
    {
        if (node is not JsonObject responses)
        {
            Problem(_openApi, pointer, "An operation needs responses.");
            return null;
        }

        var successes = new List<(string Code, JsonObject Response, string Pointer)>();
        foreach (var (code, value) in responses)
        {
            var codePointer = Pointer(pointer, code);
            if (code == "default" || code == "304" || code.StartsWith('4') || code.StartsWith('5'))
            {
                continue;
            }

            if (code is not ("200" or "201" or "202" or "204"))
            {
                Problem(_openApi, codePointer, $"A {code} answer is not supported.");
                continue;
            }

            var (response, responsePointer) = ResolveResponse(value, codePointer);
            if (response is not null)
            {
                successes.Add((code, response, responsePointer));
            }
        }

        if (successes.Count != 1)
        {
            Problem(_openApi, pointer, successes.Count == 0
                ? "An operation needs one success answer: 200, 201, 202 or 204."
                : "Two success answers are not supported.");
            return null;
        }

        var (successCode, success, successPointer) = successes[0];
        CheckKeys(_openApi, success, successPointer, ResponseKeys, "a response");
        if (successCode is "202" or "204")
        {
            // A 202 says the work was accepted and carries no body, so the SDKs read it like a 204 (spec 0018).
            if (success["content"] is not null)
            {
                Problem(_openApi, successPointer + "/content", $"A {successCode} answer has no content.");
                return null;
            }

            return new ResponseShape(ResponseKind.NoContent, null);
        }

        if (success["content"] is not JsonObject content)
        {
            Problem(_openApi, successPointer + "/content", $"A {successCode} answer needs application/json content.");
            return null;
        }

        if (content[BinaryMedia] is JsonObject bytes)
        {
            var bytesPointer = Pointer(successPointer, "content", BinaryMedia);
            CheckKeys(_openApi, content, successPointer + "/content", [BinaryMedia], "binary answer content");
            CheckKeys(_openApi, bytes, bytesPointer, ["schema"], "a media type");
            if (successCode != "200" || bytes["schema"] is not JsonObject binary || !IsBinary(binary))
            {
                Problem(_openApi, bytesPointer, $"A binary answer is a 200 whose schema is exactly {{type: string, format: binary}}.");
                return null;
            }

            return new ResponseShape(ResponseKind.Binary, null);
        }

        CheckKeys(_openApi, content, successPointer + "/content", ["application/json"], "success answer content");
        var mediaPointer = Pointer(successPointer, "content", "application/json");
        if (content["application/json"] is not JsonObject media)
        {
            Problem(_openApi, mediaPointer, $"A {successCode} answer needs application/json content.");
            return null;
        }

        CheckKeys(_openApi, media, mediaPointer, ["schema"], "a media type");
        if (media["schema"] is not JsonObject schema)
        {
            Problem(_openApi, mediaPointer + "/schema", "The answer needs a schema.");
            return null;
        }

        if (schema.Count == 0)
        {
            return new ResponseShape(ResponseKind.Unknown, null);
        }

        CheckKeys(_openApi, schema, mediaPointer + "/schema", ["$ref"], "an answer schema");
        var name = SchemaReference(schema, mediaPointer + "/schema");
        if (name is null)
        {
            return null;
        }

        _jsonUses.Add(name);
        Expect(name, mediaPointer + "/schema/$ref", s => s is ObjectSchema or MapSchema, $"An answer $ref must point to an object or free form object schema, and {name} is not one.");
        return new ResponseShape(ResponseKind.Model, name);
    }

    private (JsonObject? Response, string Pointer) ResolveResponse(JsonNode? node, string pointer)
    {
        if (node is not JsonObject response)
        {
            Problem(_openApi, pointer, "A response must be an object.");
            return (null, pointer);
        }

        if (response["$ref"] is not { } reference)
        {
            return (response, pointer);
        }

        CheckKeys(_openApi, response, pointer, ["$ref"], "a response reference");
        var target = reference.GetValueKind() == JsonValueKind.String ? (string)reference! : "";
        var name = target.StartsWith(ResponsePrefix, StringComparison.Ordinal) ? target[ResponsePrefix.Length..] : null;
        if (name is not null && _responseComponents[name] is JsonObject component)
        {
            return (component, Pointer("/components/responses", name));
        }

        Problem(_openApi, pointer + "/$ref", $"$ref {target} does not resolve.");
        return (null, pointer);
    }

    private OperationRecord ResolvePage(OperationRecord operation)
    {
        var name = operation.Response.SchemaName;
        var pointer = operation.Pointer + "/responses";
        if (name is null || !name.EndsWith("Page", StringComparison.Ordinal) || !_schemas.TryGetValue(name, out var schema))
        {
            Problem(_openApi, pointer, "A pagination: cursor operation must answer a schema whose name ends in Page.");
            return operation;
        }

        if (schema is ObjectSchema page
            && page.Properties.Count == 2
            && page.Properties.FirstOrDefault(p => p.WireName == "data") is { Required: true, Type: ArrayType { Item: NamedType item } }
            && page.Properties.FirstOrDefault(p => p.WireName == "next_cursor") is { Required: true } next
            && next.Type is ScalarType { Kind: ScalarKind.String } or NullableType { Inner: ScalarType { Kind: ScalarKind.String } })
        {
            return operation with { Response = new ResponseShape(ResponseKind.Page, item.SchemaName, name) };
        }

        Problem(_openApi, Pointer("/components/schemas", name),
            "A page schema must hold exactly data (an array of one $ref) and next_cursor (a string or null), both required.");
        return operation;
    }

    // ---- schemas ----

    private string? SchemaReference(JsonObject schema, string pointer)
    {
        var target = schema["$ref"]?.GetValueKind() == JsonValueKind.String ? (string)schema["$ref"]! : "";
        if (!target.StartsWith(SchemaPrefix, StringComparison.Ordinal))
        {
            Problem(_openApi, pointer + "/$ref", $"A schema $ref must point under {SchemaPrefix}.");
            return null;
        }

        var name = target[SchemaPrefix.Length..];
        if (_schemaComponents[name] is not JsonObject)
        {
            Problem(_openApi, pointer + "/$ref", $"$ref {target} does not resolve.");
            return null;
        }

        if (_queued.Add(name))
        {
            _pending.Enqueue((name, pointer));
        }

        return name;
    }

    private void Expect(string name, string pointer, Func<SchemaRecord, bool> expect, string message)
    {
        if (_schemaComponents[name] is not JsonObject)
        {
            Problem(_openApi, pointer, $"The schema {name} must exist.");
            return;
        }

        if (_queued.Add(name))
        {
            _pending.Enqueue((name, pointer));
        }

        _expectations.Add((name, expect, pointer, message));
    }

    private void ProcessPending()
    {
        while (_pending.TryDequeue(out var next))
        {
            var pointer = Pointer("/components/schemas", next.Name);
            if (_schemaComponents[next.Name] is JsonObject schema && ReadNamedSchema(next.Name, schema, pointer) is { } record)
            {
                _schemas[next.Name] = record;
            }
        }
    }

    private void CheckExpectations()
    {
        foreach (var (name, expect, pointer, message) in _expectations)
        {
            if (_schemas.TryGetValue(name, out var schema) && !expect(schema))
            {
                Problem(_openApi, pointer, message);
            }
        }
    }

    private static bool IsDryRunResult(SchemaRecord schema) =>
        schema is ObjectSchema o
        && o.Properties.Select(p => p.WireName).Order(StringComparer.Ordinal).SequenceEqual(["dry_run", "effects", "result", "status"], StringComparer.Ordinal)
        && o.Properties.Single(p => p.WireName == "result").Type is UnknownType;

    private SchemaRecord? ReadNamedSchema(string name, JsonObject schema, string pointer)
    {
        var description = OptionalString(_openApi, schema, pointer, "description");
        var type = schema["type"]?.GetValueKind() == JsonValueKind.String ? (string)schema["type"]! : null;

        if (type == "object" && schema["properties"] is null && schema["additionalProperties"]?.GetValueKind() == JsonValueKind.True)
        {
            CheckKeys(_openApi, schema, pointer, [.. Annotations, "type", "additionalProperties"], "a map schema");
            return new MapSchema(name, description);
        }

        if (type == "object" || schema["properties"] is not null)
        {
            CheckKeys(_openApi, schema, pointer, ObjectKeys, "an object schema");
            if (type != "object")
            {
                Problem(_openApi, pointer + "/type", "An object schema needs type: object.");
                return null;
            }

            return ReadObject(name, description, schema, pointer);
        }

        if (schema["enum"] is { } values)
        {
            CheckKeys(_openApi, schema, pointer, [.. Annotations, "type", "enum"], "an enum schema");
            if (schema["type"] is not null && type != "string")
            {
                Problem(_openApi, pointer + "/type", "An enum must be a string enum.");
                return null;
            }

            return ReadEnumValues(values, pointer + "/enum") is { } list ? new EnumSchema(name, description, list) : null;
        }

        if (type == "string")
        {
            CheckKeys(_openApi, schema, pointer, [.. Annotations, "type"], "a string schema");
            var kind = Scalar("string", schema).Kind;
            return new StringSchema(name, description, OptionalString(_openApi, schema, pointer, "pattern"), kind);
        }

        RefuseSchemaConstructs(schema, pointer);
        Problem(_openApi, pointer, "A named schema must be an object, a free form object, a string or a string enum.");
        return null;
    }

    private ObjectSchema? ReadObject(string name, string? description, JsonObject schema, string pointer)
    {
        if (schema["additionalProperties"] is { } additional && additional.GetValueKind() != JsonValueKind.False)
        {
            Problem(_openApi, pointer + "/additionalProperties", additional is JsonObject
                ? "A schema valued additionalProperties is not supported."
                : "additionalProperties must be false.");
        }

        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema["required"] is { } requiredNode)
        {
            if (requiredNode is JsonArray list && list.All(v => v?.GetValueKind() == JsonValueKind.String))
            {
                required.UnionWith(list.Select(v => (string)v!));
            }
            else
            {
                Problem(_openApi, pointer + "/required", "required must be a list of property names.");
            }
        }

        var properties = new List<PropertyRecord>();
        var propertyNodes = schema["properties"] as JsonObject ?? [];
        foreach (var (wireName, node) in propertyNodes)
        {
            var propertyPointer = Pointer(pointer, "properties", wireName);
            if (node is not JsonObject property)
            {
                Problem(_openApi, propertyPointer, "A property schema must be an object.");
                continue;
            }

            if (ReadPropertySchema(property, propertyPointer) is { } type)
            {
                properties.Add(new PropertyRecord(wireName, type, required.Contains(wireName),
                    OptionalString(_openApi, property, propertyPointer, "description"), IsSecretInput(property)));
            }
        }

        foreach (var missing in required.Where(r => !propertyNodes.ContainsKey(r)).Order(StringComparer.Ordinal))
        {
            Problem(_openApi, pointer + "/required", $"{missing} is required but is not a property.");
        }

        return new ObjectSchema(name, description, properties);
    }

    /// <summary>A secret input (spec 0070, AC-6): <c>writeOnly: true</c> with <c>format: password</c>.</summary>
    private static bool IsSecretInput(JsonObject schema) =>
        schema["writeOnly"] is JsonValue writeOnly && writeOnly.TryGetValue<bool>(out var on) && on
        && schema["format"]?.GetValueKind() == JsonValueKind.String && (string)schema["format"]! == "password";

    private TypeRef? ReadPropertySchema(JsonObject schema, string pointer)
    {
        if (schema.Count == 0)
        {
            return UnknownType.Instance;
        }

        RefuseSchemaConstructs(schema, pointer);
        CheckKeys(_openApi, schema, pointer, PropertyKeys, "a property schema");

        if (schema["$ref"] is not null)
        {
            var name = SchemaReference(schema, pointer);
            return name is null ? null : new NamedType(name);
        }

        if (schema["oneOf"] is { } oneOf)
        {
            return ReadNullableReference(oneOf, pointer + "/oneOf");
        }

        var (type, nullable) = ReadTypeKeyword(schema, pointer);
        if (schema["enum"] is { } values)
        {
            if (type is not (null or "string"))
            {
                Problem(_openApi, pointer + "/type", "An enum must be a string enum.");
                return null;
            }

            var list = ReadEnumValues(values, pointer + "/enum");
            return list is null ? null : Nullable(new InlineEnumType(list), nullable);
        }

        if (schema["const"] is not null && type != "string")
        {
            Problem(_openApi, pointer + "/const", "const is accepted on a string only.");
            return null;
        }

        switch (type)
        {
            case "array":
                if (schema["items"] is not JsonObject items)
                {
                    Problem(_openApi, pointer + "/items", "An array needs items.");
                    return null;
                }

                var item = ReadPropertySchema(items, pointer + "/items");
                return item is null ? null : Nullable(new ArrayType(item), nullable);
            case "object":
                Problem(_openApi, pointer + "/type", "An inline object as a property is not supported. Name it under components/schemas.");
                return null;
            case "string" when schema["format"]?.GetValueKind() == JsonValueKind.String && (string)schema["format"]! == "binary":
                return Nullable(BinaryType.Instance, nullable);
            case not null when ScalarTypes.Contains(type):
                if (schema["items"] is not null)
                {
                    Problem(_openApi, pointer + "/items", "items is accepted on an array only.");
                }

                return Nullable(Scalar(type, schema), nullable);
            case null:
                Problem(_openApi, pointer, "A property schema needs a type, a $ref or an enum.");
                return null;
            default:
                Problem(_openApi, pointer + "/type", $"The type {type} is not supported.");
                return null;
        }
    }

    private (string? Type, bool Nullable) ReadTypeKeyword(JsonObject schema, string pointer)
    {
        switch (schema["type"])
        {
            case null:
                return (null, false);
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                return ((string)v!, false);
            case JsonArray list when list.Count == 2 && list.All(t => t?.GetValueKind() == JsonValueKind.String):
                var names = list.Select(t => (string)t!).ToList();
                if (names.Contains("null"))
                {
                    var other = names.First(n => n != "null");
                    if (other != "null")
                    {
                        return (other, true);
                    }
                }

                break;
        }

        Problem(_openApi, pointer + "/type", "type must be one name, or a list of null and one name.");
        return ("invalid", false);
    }

    private NullableType? ReadNullableReference(JsonNode node, string pointer)
    {
        if (node is JsonArray { Count: 2 } list && list.All(c => c is JsonObject))
        {
            var nullIndex = list.ToList().FindIndex(c => c is JsonObject o && o.Count == 1 && o["type"]?.GetValueKind() == JsonValueKind.String && (string)o["type"]! == "null");
            var other = nullIndex switch
            {
                0 => (JsonObject)list[1]!,
                1 => (JsonObject)list[0]!,
                _ => null,
            };
            if (other is not null && other["$ref"] is not null && other.Count == 1)
            {
                var otherPointer = Pointer(pointer, Index(1 - nullIndex));
                var name = SchemaReference(other, otherPointer);
                return name is null ? null : new NullableType(new NamedType(name));
            }
        }

        Problem(_openApi, pointer, "oneOf is accepted only as exactly {type: null} and one $ref.");
        return null;
    }

    private void RefuseSchemaConstructs(JsonObject schema, string pointer)
    {
        foreach (var keyword in new[] { "allOf", "anyOf", "not", "discriminator" })
        {
            if (schema.ContainsKey(keyword))
            {
                Problem(_openApi, pointer + "/" + keyword, $"{keyword} is not supported.");
                schema.Remove(keyword);
            }
        }
    }

    private List<string>? ReadEnumValues(JsonNode values, string pointer)
    {
        if (values is JsonArray list && list.Count > 0 && list.All(v => v?.GetValueKind() == JsonValueKind.String))
        {
            var result = list.Select(v => (string)v!).ToList();
            if (result.Distinct(StringComparer.Ordinal).Count() != result.Count)
            {
                Problem(_openApi, pointer, "An enum lists a value twice.");
                return null;
            }

            return result;
        }

        Problem(_openApi, pointer, "enum must be a list of strings.");
        return null;
    }

    private static ScalarType Scalar(string type, JsonObject schema) => type switch
    {
        "string" when schema["format"]?.GetValueKind() == JsonValueKind.String && (string)schema["format"]! == "date-time"
            => new ScalarType(ScalarKind.DateTime),
        "string" => new ScalarType(ScalarKind.String),
        "integer" => new ScalarType(ScalarKind.Integer),
        "number" => new ScalarType(ScalarKind.Number),
        _ => new ScalarType(ScalarKind.Boolean),
    };

    private static bool IsBinary(JsonObject schema) =>
        schema.Count == 2
        && schema["type"]?.GetValueKind() == JsonValueKind.String && (string)schema["type"]! == "string"
        && schema["format"]?.GetValueKind() == JsonValueKind.String && (string)schema["format"]! == "binary";

    private static TypeRef Nullable(TypeRef type, bool nullable) => nullable ? new NullableType(type) : type;

    // ---- helpers ----

    private string? HintName(JsonObject hint, string pointer, string key)
    {
        var value = OptionalString(_openApi, hint, pointer, key);
        if (value is null || !SnakeName().IsMatch(value))
        {
            Problem(_openApi, Pointer(pointer, key), $"{key} must be a snake_case name.");
            return null;
        }

        return value;
    }

    private bool HintBool(JsonObject hint, string pointer, string key)
    {
        switch (hint[key]?.GetValueKind())
        {
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            default:
                Problem(_openApi, Pointer(pointer, key), $"{key} must be true or false.");
                return false;
        }
    }

    private T BadHint<T>(string pointer, string key, string? value, string allowed)
        where T : struct
    {
        Problem(_openApi, Pointer(pointer, key), $"{key} is {value ?? "missing"}, but must be {allowed}.");
        return default;
    }

    private string? OptionalString(string file, JsonObject obj, string pointer, string key)
    {
        if (obj[key] is not { } value)
        {
            return null;
        }

        if (value.GetValueKind() == JsonValueKind.String)
        {
            return (string)value!;
        }

        Problem(file, Pointer(pointer, key), $"{key} must be a string.");
        return null;
    }

    private string? RequiredString(string file, JsonObject obj, string pointer, string key)
    {
        var value = OptionalString(file, obj, pointer, key);
        if (value is null && obj[key] is null)
        {
            Problem(file, Pointer(pointer, key), $"{key} is required.");
        }

        return value;
    }

    private void CheckKeys(string file, JsonObject obj, string pointer, HashSet<string> allowed, string where)
    {
        foreach (var key in obj.Select(p => p.Key).Where(k => !allowed.Contains(k)))
        {
            Problem(file, Pointer(pointer, key), $"{key} is not accepted in {where}.");
        }
    }

    private void Problem(string file, string pointer, string message) => _problems.Add(new ContractProblem(file, pointer, message));

    private static string Index(int i) => i.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Appends RFC 6901 escaped segments to a JSON pointer.</summary>
    public static string Pointer(string pointer, params string[] segments) =>
        pointer + string.Concat(segments.Select(s => "/" + s.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal)));

    [GeneratedRegex(@"\{([^{}]+)\}")]
    private static partial Regex PathPart();

    [GeneratedRegex("^[a-z][a-z0-9]*(_[a-z0-9]+)*\\z")]
    private static partial Regex SnakeName();
}
