using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Api.Contract;

/// <summary>
/// The post pass on the OpenAPI tree (spec 0007, "OpenAPI rules", "Schemas", "Ordering rules"). Runs after the
/// framework has written the document, so the result never depends on the order endpoints were mapped: named ID and
/// shared schemas, tags from the group, the shared headers, parameters and responses, the declared error responses,
/// closed request types and required response fields, pruning, and the fixed order.
/// </summary>
internal static partial class ContractPostPass
{
    private const string Schemas = "#/components/schemas/";
    private static readonly string[] MethodOrder = ["get", "post", "patch", "delete"];
    private static readonly string[] StandardHeaders = [ApiHeaders.RequestId, ApiHeaders.RateLimitLimit, ApiHeaders.RateLimitRemaining, ApiHeaders.RateLimitReset];

    public static void Apply(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var components = Child(document, "components");
        var schemas = Child(components, "schemas");

        NameSharedSchemas(document, schemas);
        NameIds(document, schemas);
        AddSharedComponents(components);
        foreach (var (_, method, operation) in ContractLint.Operations(document))
        {
            Tag(operation);
            Secure(method, operation);
            AddParameters(method, operation);
            AddResponses(method, operation);
        }

        Tags(document);
        StreamedBodies(document, schemas);
        Prune(document, schemas);
        CloseAndRequire(document, schemas);
        OpenFreeForms(schemas);
        CloseNamedEnums(schemas);
        RemoveExtension(document, ContractSchemaTransformer.OmitNullExtension);
        RemoveExtension(document, ContractOperationTransformer.ErrorStatusesExtension);
        RemoveExtension(document, ContractOperationTransformer.AnonymousExtension);
        RemoveExtension(document, ContractOperationTransformer.GuestsExtension);
        RemoveExtension(document, ContractOperationTransformer.ConsoleOnlyExtension);
        RemoveExtension(document, ContractOperationTransformer.ProjectExtension);
        RemoveExtension(document, ContractOperationTransformer.IgnoresIdempotencyExtension);
        RemoveExtension(document, ContractOperationTransformer.WithoutLocationExtension);
        Order(document);
    }

    // Spec 0041: bytes on the wire. A Stream is an inline binary string (a download's answer, an upload's file part),
    // never a component; a multipart form's fields are optional but never null, and a field holding a JSON object says
    // so with its part's content type.
    private static void StreamedBodies(JsonObject document, JsonObject schemas)
    {
        InlineStreams(document);
        schemas.Remove("Stream");
        foreach (var (_, _, operation) in ContractLint.Operations(document))
        {
            // An upload's route takes any content type so its handler answers a wrong one itself; the contract
            // names only the form.
            if (operation["requestBody"]?["content"] is JsonObject content && content.ContainsKey("multipart/form-data"))
            {
                foreach (var other in content.Select(c => c.Key).Where(k => k != "multipart/form-data").ToList())
                {
                    content.Remove(other);
                }
            }

            if (operation["requestBody"]?["content"]?["multipart/form-data"] is not JsonObject media
                || media["schema"]?["$ref"]?.GetValue<string>() is not { } reference
                || schemas[reference[Schemas.Length..]] is not JsonObject form
                || form["properties"] is not JsonObject properties)
            {
                continue;
            }

            var encoding = new JsonObject();
            foreach (var name in properties.Select(p => p.Key).ToList())
            {
                var field = NonNull(properties[name]!);
                properties[name] = field;
                if (field["$ref"]?.GetValue<string>() is { } fieldReference
                    && schemas[fieldReference[Schemas.Length..]]?["type"]?.GetValue<string>() == "object")
                {
                    encoding[name] = new JsonObject { ["contentType"] = "application/json" };
                }
            }

            if (encoding.Count > 0)
            {
                media["encoding"] = encoding;
            }
        }
    }

    private static void InlineStreams(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject value:
                if (value["$ref"]?.GetValue<string>() == Schemas + "Stream")
                {
                    value.Remove("$ref");
                    value["type"] = "string";
                    value["format"] = "binary";
                }

                foreach (var (_, child) in value.ToList())
                {
                    InlineStreams(child);
                }

                break;
            case JsonArray items:
                foreach (var child in items.ToList())
                {
                    InlineStreams(child);
                }

                break;
        }
    }

    // A form field's schema without its null branch.
    private static JsonNode NonNull(JsonNode field)
    {
        if (field["oneOf"] is JsonArray choices && choices.Count == 2
            && choices.FirstOrDefault(c => c?["type"]?.GetValue<string>() == "null") is { } nullBranch)
        {
            return choices.First(c => !ReferenceEquals(c, nullBranch))!.DeepClone();
        }

        if (field["type"] is JsonArray types && types.Count == 2 && types.Any(t => t?.GetValue<string>() == "null"))
        {
            var copy = field.DeepClone().AsObject();
            copy["type"] = types.First(t => t?.GetValue<string>() != "null")!.GetValue<string>();
            return copy;
        }

        return field.DeepClone();
    }

    // Spec 0032: a free form object (a row) takes any keys, and says so.
    private static void OpenFreeForms(JsonObject schemas)
    {
        foreach (var (_, node) in schemas)
        {
            if (node is JsonObject schema && schema.Remove(ContractSchemaTransformer.FreeFormExtension))
            {
                schema["additionalProperties"] = true;
            }
        }
    }

    // A named enum is generated from its first use, so a nullable first use (OnDelete? in spec 0028) leaves null in the
    // enum list. A named schema states only its values: every nullable use already wraps the reference in oneOf with
    // a null branch, so the null comes out of the list here.
    private static void CloseNamedEnums(JsonObject schemas)
    {
        foreach (var (_, node) in schemas)
        {
            if (node is JsonObject { } schema && schema["enum"] is JsonArray values && values.Any(v => v is null))
            {
                foreach (var nil in values.Where(v => v is null).ToList())
                {
                    values.Remove(nil);
                }
            }
        }
    }

    // The shared components were added whole by the document transformer, each with its nested types inline. Every
    // inline copy of one becomes a reference to it, compared with the components as they were before any change.
    private static void NameSharedSchemas(JsonObject document, JsonObject schemas)
    {
        var shared = new List<(string Name, JsonNode Schema)>();
        foreach (var (name, schema) in schemas)
        {
            if (schema is JsonObject o && o.Remove(ContractDocumentTransformer.SharedExtension))
            {
                shared.Add((name, o.DeepClone()));
            }
        }

        if (shared.Count == 0)
        {
            return;
        }

        JsonNode? ToReference(JsonObject node) =>
            shared.Where(s => JsonNode.DeepEquals(s.Schema, node)).Select(s => s.Name).FirstOrDefault() is { } match ? Reference(match) : null;

        // Replace never hands over the node it starts from, so a component is never replaced by a reference to itself.
        foreach (var (_, schema) in schemas.ToList())
        {
            Replace(schema, ToReference);
        }

        Replace(document["paths"], ToReference);
    }

    // An ID is a named schema: every inline copy (type string with an ID pattern) becomes a reference to it, and a
    // nullable copy becomes oneOf null or the reference.
    private static void NameIds(JsonObject document, JsonObject schemas)
    {
        JsonNode? ToReference(JsonObject node)
        {
            if (node["pattern"] is not JsonValue pattern || !pattern.TryGetValue<string>(out var text)
                || IdPattern().Match(text) is not { Success: true } match || OrvanoId.FindByPrefix(match.Groups[1].Value) is not { } kind)
            {
                return null;
            }

            var nullable = node["type"] is JsonArray types && types.Any(t => t?.GetValue<string>() == "null");
            var name = kind.ClrType.Name;
            if (!schemas.ContainsKey(name))
            {
                schemas[name] = new JsonObject { ["type"] = "string", ["pattern"] = WireSchemaRules.IdPattern(kind.Prefix) };
            }

            JsonObject result = nullable
                ? new JsonObject { ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "null" }, Reference(name)) }
                : Reference(name);
            if (node["description"] is JsonValue description)
            {
                result["description"] = description.DeepClone();
            }

            return result;
        }

        foreach (var (_, schema) in schemas.ToList())
        {
            Replace(schema, ToReference);
        }

        Replace(document["paths"], ToReference);
    }

    private static void AddSharedComponents(JsonObject components)
    {
        var headers = Child(components, "headers");
        headers[ApiHeaders.RequestId] = Header("The request's ID. Quote it when you report a problem.", "string", required: true);
        headers[ApiHeaders.RateLimitLimit] = Header("Your limit in the current window. Absent when the server has rate limits off.", "integer");
        headers[ApiHeaders.RateLimitRemaining] = Header("Requests left in the current window. Absent when the server has rate limits off.", "integer");
        headers[ApiHeaders.RateLimitReset] = Header("Whole seconds until the current window ends. Absent when the server has rate limits off.", "integer");
        headers[ApiHeaders.Location] = Header("The address of the created resource, a path under /v1/.", "string", required: true);
        headers[ApiHeaders.RetryAfter] = Header("Whole seconds to wait before trying again.", "integer");
        headers[ApiHeaders.IdempotencyReplayed] = Header("true when the answer is replayed from an earlier request with the same Idempotency-Key.", "boolean");

        // Spec 0045: the tus 1.0.0 headers of a resumable upload's answers.
        headers[ApiHeaders.TusResumable] = Header("The tus version the server speaks: 1.0.0. On every answer of a tus operation.", "string", required: true);
        headers[ApiHeaders.TusVersion] = Header("The tus versions the server supports: 1.0.0.", "string", required: true);
        headers[ApiHeaders.UploadOffset] = Header("The bytes of the upload stored so far. Send the next chunk from here.", "integer", required: true);
        headers[ApiHeaders.UploadOffset + OptionalSuffix] = Header("The bytes of the upload stored so far, when the answer concerns an upload the caller may move.", "integer");
        headers[ApiHeaders.UploadLength] = Header("The upload's total size in bytes.", "integer", required: true);
        headers[ApiHeaders.UploadExpires] = Header("When the upload expires unless more bytes arrive, an RFC 9110 date.", "string", required: true);
        headers[ApiHeaders.FileId] = Header("The file the finished upload became (fil_...). Only once every byte arrived.", "string");

        // Spec 0010: the console session, on management operations. Spec 0013: a server key, on client and server ones.
        Child(components, "securitySchemes")[SessionScheme] = new JsonObject
        {
            ["type"] = "apiKey",
            ["in"] = "cookie",
            ["name"] = ApiHeaders.SessionCookie,
            ["description"] = "A console session, set by signing in to the console. Every change made with it also needs the Orvano-Csrf header.",
        };
        Child(components, "securitySchemes")[BearerScheme] = new JsonObject
        {
            ["type"] = "http",
            ["scheme"] = "bearer",
            ["description"] = "A server key (ork_...) or an agent token (ora_...) of the project, or an end user's access token (an ES256 JWT from a session), sent as Authorization: Bearer <token>. A key or an agent token may call client and server operations, each only with the scope in x-orvano-scope; an access token may call only client operations. A server rendered app may also send Orvano-Forwarding-Key (a key holding only auth.forward_client_ip) with Orvano-Client-Ip (the end user's IPv4 or IPv6 address) on any client or server operation in a project, so limits and sessions see the end user's address.",
        };

        // Spec 0031: a CLI login, on the management operations it may call.
        Child(components, "securitySchemes")[CliLoginScheme] = new JsonObject
        {
            ["type"] = "http",
            ["scheme"] = "bearer",
            ["description"] = "A CLI login token (orl_...), from orvano login, sent as Authorization: Bearer <token>. It acts as the account that approved it, with that account's role, on management operations only, and needs no Orvano-Csrf header.",
        };

        // Spec 0033: an agent token, on the management operations open to agents (x-orvano-agent-scope).
        Child(components, "securitySchemes")[AgentTokenScheme] = new JsonObject
        {
            ["type"] = "http",
            ["scheme"] = "bearer",
            ["description"] = "An agent token (ora_...) a developer or admin issued for one project, sent as Authorization: Bearer <token>. On management operations it may call only those with x-orvano-agent-scope, holding that scope (none: any live token), and never more than its issuer's current role allows.",
        };

        var parameters = Child(components, "parameters");
        parameters["Csrf"] = new JsonObject
        {
            ["name"] = ApiHeaders.Csrf,
            ["in"] = "header",
            ["description"] = "The csrf_token of the console session. Required on every change made with the session cookie.",
            ["schema"] = new JsonObject { ["type"] = "string" },
        };
        parameters["Project"] = new JsonObject
        {
            ["name"] = ApiHeaders.Project,
            ["in"] = "header",
            ["required"] = true,
            ["description"] = "The ID of the project the call acts in (prj_...).",
            ["schema"] = new JsonObject { ["type"] = "string", ["pattern"] = WireSchemaRules.IdPattern(Orvano.Wire.Ids.ProjectId.Prefix) },
        };
        parameters["ProjectOptional"] = new JsonObject
        {
            ["name"] = ApiHeaders.Project,
            ["in"] = "header",
            ["required"] = false,
            ["description"] = "The ID of the project the call acts in (prj_...). A key always acts in its own project, so leave it out, or send the key's own project; any other answers project.mismatch.",
            ["schema"] = new JsonObject { ["type"] = "string", ["pattern"] = WireSchemaRules.IdPattern(Orvano.Wire.Ids.ProjectId.Prefix) },
        };
        parameters["IdempotencyKey"] = new JsonObject
        {
            ["name"] = ApiHeaders.IdempotencyKey,
            ["in"] = "header",
            ["description"] = "A label of your choice, such as a UUID, that makes a retry of this call harmless.",
            ["schema"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 255 },
        };
        parameters["DryRun"] = new JsonObject
        {
            ["name"] = ApiHeaders.DryRun,
            ["in"] = "header",
            ["description"] = "true runs the call without changing anything and answers 200 with a DryRunResult.",
            ["schema"] = new JsonObject { ["type"] = "boolean" },
        };
        // Spec 0045: the tus 1.0.0 request headers.
        parameters["TusResumable"] = new JsonObject
        {
            ["name"] = ApiHeaders.TusResumable,
            ["in"] = "header",
            ["required"] = true,
            ["description"] = "The tus version the client speaks. Must be 1.0.0, else the answer is 412 storage.tus_version_unsupported.",
            ["schema"] = new JsonObject { ["type"] = "string", ["const"] = ApiHeaders.TusProtocolVersion },
        };
        parameters["UploadLength"] = new JsonObject
        {
            ["name"] = ApiHeaders.UploadLength,
            ["in"] = "header",
            ["required"] = true,
            ["description"] = "The file's total size in bytes: 1 to 19 digits, no sign, no leading zero.",
            ["schema"] = new JsonObject { ["type"] = "string", ["pattern"] = "^(0|[1-9][0-9]{0,18})$" },
        };
        parameters["UploadMetadata"] = new JsonObject
        {
            ["name"] = ApiHeaders.UploadMetadata,
            ["in"] = "header",
            ["description"] = "Comma separated key and base64 value pairs, at most 32 KiB: name (else filename), filetype (else type), metadata (a JSON object) and owner_id. Other keys are ignored.",
            ["schema"] = new JsonObject { ["type"] = "string", ["maxLength"] = 32 * 1024 },
        };
        parameters["UploadOffset"] = new JsonObject
        {
            ["name"] = ApiHeaders.UploadOffset,
            ["in"] = "header",
            ["required"] = true,
            ["description"] = "Where this chunk starts: the upload's current offset, as HEAD answers it.",
            ["schema"] = new JsonObject { ["type"] = "string", ["pattern"] = "^(0|[1-9][0-9]{0,18})$" },
        };
        parameters["Limit"] = new JsonObject
        {
            ["name"] = "limit",
            ["in"] = "query",
            ["description"] = "How many items the page holds at most.",
            ["schema"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 200, ["default"] = 50 },
        };
        parameters["Cursor"] = new JsonObject
        {
            ["name"] = "cursor",
            ["in"] = "query",
            ["description"] = "The next_cursor of the previous page. Leave it out for the first page.",
            ["schema"] = new JsonObject { ["type"] = "string" },
        };

        var responses = Child(components, "responses");
        var problemHeaders = HeaderRefs([.. StandardHeaders, ApiHeaders.RetryAfter]);
        responses["Problem"] = new JsonObject
        {
            ["description"] = "An error. The `code` says which one.",
            ["headers"] = problemHeaders,
            ["content"] = ProblemContent(),
        };
    }

    private static void Tag(JsonObject operation)
    {
        operation.Remove("tags");
        if (operation["x-orvano-sdk"]?["group"] is JsonValue group)
        {
            var keys = operation.Select(p => p.Key).ToList();
            operation["tags"] = new JsonArray(group.DeepClone());
            Reorder(operation, ["tags", .. keys]);
        }
    }

    private const string SessionScheme = "session";

    private const string BearerScheme = "bearer";

    private const string CliLoginScheme = "cliLogin";

    private const string AgentTokenScheme = "agentToken";

    // Spec 0010: an anonymous operation needs no credentials (security: []); any other needs a caller: a console session
    // on management operations, where a change carries the CSRF header, and a server key on client and server ones
    // (spec 0013).
    private static void Secure(string method, JsonObject operation)
    {
        var anonymous = operation[ContractOperationTransformer.AnonymousExtension] is not null;
        var keyed = IsKeySurface(operation);
        var consoleOnly = operation[ContractOperationTransformer.ConsoleOnlyExtension] is not null;
        operation["security"] = anonymous ? new JsonArray()
            : operation[ContractOperationTransformer.GuestsExtension] is not null
                // Spec 0030, AC-8: no credential (a guest) or a bearer token.
                ? new JsonArray(new JsonObject(), new JsonObject { [BearerScheme] = new JsonArray() })
            : keyed ? new JsonArray(new JsonObject { [BearerScheme] = new JsonArray() })
            : consoleOnly ? new JsonArray(new JsonObject { [SessionScheme] = new JsonArray() })
            : operation[ContractOperationTransformer.AgentScopeExtension] is not null
                // Spec 0033: a management operation open to agents takes an agent token too.
                ? new JsonArray(new JsonObject { [SessionScheme] = new JsonArray() }, new JsonObject { [CliLoginScheme] = new JsonArray() }, new JsonObject { [AgentTokenScheme] = new JsonArray() })
            : new JsonArray(new JsonObject { [SessionScheme] = new JsonArray() }, new JsonObject { [CliLoginScheme] = new JsonArray() });
        if (!anonymous && !keyed && ApiPaths.IsMutating(method.ToUpperInvariant()))
        {
            var parameters = operation["parameters"] as JsonArray ?? [];
            parameters.Add(new JsonObject { ["$ref"] = "#/components/parameters/Csrf" });
            operation["parameters"] = parameters;
        }
    }

    private static bool IsKeySurface(JsonObject operation) =>
        operation["x-orvano-sdk"]?["surface"]?.GetValue<string>() is "client" or "server";

    private static void AddParameters(string method, JsonObject operation)
    {
        var added = new List<string>();
        if (IsTus(operation))
        {
            added.Add("TusResumable");
            if (method == "post")
            {
                added.AddRange(["UploadLength", "UploadMetadata"]);
            }
            else if (method == "patch")
            {
                added.Add("UploadOffset");
            }
        }

        if (operation[ContractOperationTransformer.ProjectExtension] is not null)
        {
            // Spec 0013: a server operation runs in the key's own project, so the header is optional there.
            added.Add(operation["x-orvano-sdk"]?["surface"]?.GetValue<string>() == "server" ? "ProjectOptional" : "Project");
        }

        if (ApiPaths.IsMutating(method.ToUpperInvariant()))
        {
            added.AddRange(operation[ContractOperationTransformer.IgnoresIdempotencyExtension] is null ? ["IdempotencyKey", "DryRun"] : ["DryRun"]);
        }

        if (operation["x-orvano-sdk"]?["pagination"]?.GetValue<string>() == "cursor")
        {
            added.AddRange(["Limit", "Cursor"]);
        }

        if (added.Count == 0)
        {
            return;
        }

        var parameters = operation["parameters"] as JsonArray ?? [];
        foreach (var name in added)
        {
            parameters.Add(new JsonObject { ["$ref"] = "#/components/parameters/" + name });
        }

        operation["parameters"] = parameters;
    }

    private static void AddResponses(string method, JsonObject operation)
    {
        var responses = Child(operation, "responses");
        var mutating = ApiPaths.IsMutating(method.ToUpperInvariant());
        foreach (var (status, response) in responses.ToList())
        {
            if (response is not JsonObject r || r.ContainsKey("$ref"))
            {
                continue;
            }

            var names = new List<string>(StandardHeaders);
            if (status == "201" && operation[ContractOperationTransformer.WithoutLocationExtension] is null)
            {
                names.Add(ApiHeaders.Location);
            }

            if (mutating && status.StartsWith('2') && operation[ContractOperationTransformer.IgnoresIdempotencyExtension] is null)
            {
                names.Add(ApiHeaders.IdempotencyReplayed);
            }

            if (IsTus(operation))
            {
                names.AddRange(TusSuccessHeaders(method));
            }

            r["headers"] = HeaderRefs(names);
        }

        if (operation["x-orvano-error-statuses"] is JsonObject statuses)
        {
            foreach (var (status, codes) in statuses)
            {
                List<string> names = [.. StandardHeaders];
                if (IsTus(operation))
                {
                    names.Add(ApiHeaders.TusResumable);
                    names.AddRange(status switch
                    {
                        "409" => [ApiHeaders.UploadOffset + OptionalSuffix, ApiHeaders.FileId],
                        "412" => [ApiHeaders.TusVersion],
                        "423" => [ApiHeaders.RetryAfter],
                        _ => [],
                    });
                }

                responses[status] = new JsonObject
                {
                    ["description"] = codes?.GetValue<string>(),
                    ["headers"] = HeaderRefs(names),
                    ["content"] = ProblemContent(),
                };
            }
        }

        responses["default"] = new JsonObject { ["$ref"] = "#/components/responses/Problem" };
    }

    private const string OptionalSuffix = "Optional";

    private static bool IsTus(JsonObject operation) => operation[ContractOperationTransformer.TusExtension] is not null;

    // Spec 0045: the headers of a tus operation's success, by its method (create, head, append, cancel).
    private static string[] TusSuccessHeaders(string method) => method switch
    {
        "post" => [ApiHeaders.TusResumable, ApiHeaders.UploadOffset, ApiHeaders.UploadExpires],
        "head" => [ApiHeaders.TusResumable, ApiHeaders.UploadOffset, ApiHeaders.UploadLength, ApiHeaders.UploadExpires, ApiHeaders.FileId],
        "patch" => [ApiHeaders.TusResumable, ApiHeaders.UploadOffset, ApiHeaders.UploadExpires, ApiHeaders.FileId],
        _ => [ApiHeaders.TusResumable],
    };

    private static void Tags(JsonObject document)
    {
        var groups = ContractLint.Operations(document)
            .Select(o => o.Operation["x-orvano-sdk"]?["group"]?.GetValue<string>())
            .OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        document.Remove("tags");
        if (groups.Count > 0)
        {
            document["tags"] = new JsonArray([.. groups.Select(g => (JsonNode)new JsonObject { ["name"] = g })]);
        }
    }

    // Every schema nothing references goes, except the shared ones and what they reach.
    private static void Prune(JsonObject document, JsonObject schemas)
    {
        var reachable = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(ContractDocument.SharedSchemas);
        foreach (var name in SchemaRefs(document["paths"]).Concat(SchemaRefs(document["components"]?["responses"])).Concat(SchemaRefs(document["components"]?["parameters"])).Concat(SchemaRefs(document["components"]?["headers"])))
        {
            queue.Enqueue(name);
        }

        while (queue.TryDequeue(out var name))
        {
            if (reachable.Add(name) && schemas[name] is { } schema)
            {
                foreach (var inner in SchemaRefs(schema))
                {
                    queue.Enqueue(inner);
                }
            }
        }

        foreach (var name in schemas.Select(s => s.Key).Where(n => !reachable.Contains(n)).ToList())
        {
            schemas.Remove(name);
        }
    }

    // A schema reachable from a request body is closed; one reachable only from responses requires every field the
    // server always sends; one reachable from both stays closed and keeps the generator's required.
    private static void CloseAndRequire(JsonObject document, JsonObject schemas)
    {
        var requestRoots = new List<JsonNode>();
        var responseRoots = new List<JsonNode>();
        foreach (var (_, _, operation) in ContractLint.Operations(document))
        {
            requestRoots.AddRange(MediaSchemas(operation["requestBody"]));
            foreach (var (_, response) in operation["responses"] as JsonObject ?? [])
            {
                responseRoots.AddRange(MediaSchemas(response));
            }
        }

        var fromRequests = Reach(requestRoots.SelectMany(SchemaRefs), schemas);
        var fromResponses = Reach(responseRoots.SelectMany(SchemaRefs).Concat(SchemaRefs(document["components"]?["responses"])).Concat(ContractDocument.SharedSchemas), schemas);

        foreach (var root in requestRoots)
        {
            Shape(root, request: true);
        }

        foreach (var root in responseRoots)
        {
            Shape(root, request: false);
        }

        foreach (var (name, schema) in schemas)
        {
            if (fromRequests.Contains(name))
            {
                Shape(schema, request: true);
            }
            else if (fromResponses.Contains(name))
            {
                Shape(schema, request: false);
            }
        }
    }

    private static HashSet<string> Reach(IEnumerable<string> roots, JsonObject schemas)
    {
        var reached = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(roots);
        while (queue.TryDequeue(out var name))
        {
            if (reached.Add(name) && schemas[name] is { } schema)
            {
                foreach (var inner in SchemaRefs(schema))
                {
                    queue.Enqueue(inner);
                }
            }
        }

        return reached;
    }

    // Applies the rule to every object schema in the tree, without following references.
    private static void Shape(JsonNode? node, bool request)
    {
        if (node is not JsonObject schema)
        {
            return;
        }

        if (schema["properties"] is JsonObject properties)
        {
            if (request)
            {
                schema["additionalProperties"] = false;
            }
            else
            {
                var omitted = (schema[ContractSchemaTransformer.OmitNullExtension] as JsonArray)?.Select(n => n!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
                var required = properties.Select(p => p.Key).Where(k => !omitted.Contains(k)).ToList();
                schema.Remove("required");
                if (required.Count > 0)
                {
                    // required sits before type, where the framework puts it.
                    var keys = schema.Select(p => p.Key).ToList();
                    schema["required"] = new JsonArray([.. required.Select(k => JsonValue.Create(k))]);
                    ContractPostPass.Reorder(schema, ["required", .. keys]);
                }
            }

            foreach (var (_, property) in properties)
            {
                Shape(property, request);
            }
        }

        Shape(schema["items"], request);
        if (schema["additionalProperties"] is JsonObject additional)
        {
            Shape(additional, request);
        }

        foreach (var keyword in (string[])["oneOf", "anyOf", "allOf"])
        {
            foreach (var option in schema[keyword] as JsonArray ?? [])
            {
                Shape(option, request);
            }
        }
    }

    // paths sorted, methods in a fixed order, components sorted, responses sorted with default last, tags sorted.
    private static void Order(JsonObject document)
    {
        if (document["paths"] is JsonObject paths)
        {
            SortKeys(paths, StringComparer.Ordinal);
            foreach (var (_, item) in paths)
            {
                if (item is not JsonObject pathItem)
                {
                    continue;
                }

                Reorder(pathItem, [.. MethodOrder.Where(pathItem.ContainsKey), .. pathItem.Select(p => p.Key).Where(k => !MethodOrder.Contains(k)).Order(StringComparer.Ordinal)]);
                foreach (var method in MethodOrder)
                {
                    if (pathItem[method] is not JsonObject operation)
                    {
                        continue;
                    }

                    if (operation["responses"] is JsonObject responses)
                    {
                        Reorder(responses, [.. responses.Select(r => r.Key).Where(k => k != "default").Order(StringComparer.Ordinal), .. responses.ContainsKey("default") ? ["default"] : Array.Empty<string>()]);
                    }

                    if (operation["x-orvano-errors"] is JsonArray errors)
                    {
                        var sorted = errors.Select(e => e!.GetValue<string>()).Order(StringComparer.Ordinal).ToList();
                        errors.Clear();
                        foreach (var code in sorted)
                        {
                            errors.Add(code);
                        }
                    }
                }
            }
        }

        if (document["components"] is JsonObject components)
        {
            SortKeys(components, StringComparer.Ordinal);
            foreach (var (_, map) in components)
            {
                if (map is JsonObject entries)
                {
                    SortKeys(entries, StringComparer.Ordinal);
                }
            }
        }
    }

    internal static void SortKeys(JsonObject node, IComparer<string> comparer) =>
        Reorder(node, [.. node.Select(p => p.Key).Order(comparer)]);

    internal static void Reorder(JsonObject node, IReadOnlyList<string> keys)
    {
        var values = keys.Distinct(StringComparer.Ordinal).Where(node.ContainsKey).Select(k => (Key: k, Value: node[k])).ToList();
        node.Clear();
        foreach (var (key, value) in values)
        {
            node[key] = value;
        }
    }

    // Walks the tree top down. Where the function gives a node, it replaces the object and the walk does not descend.
    private static void Replace(JsonNode? node, Func<JsonObject, JsonNode?> replacement)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, value) in o.ToList())
                {
                    if (value is JsonObject child && replacement(child) is { } replaced)
                    {
                        o[key] = replaced;
                    }
                    else
                    {
                        Replace(value, replacement);
                    }
                }

                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                {
                    if (a[i] is JsonObject child && replacement(child) is { } replaced)
                    {
                        a[i] = replaced;
                    }
                    else
                    {
                        Replace(a[i], replacement);
                    }
                }

                break;
        }
    }

    private static IEnumerable<string> SchemaRefs(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, value) in o)
                {
                    if (key == "$ref" && value is JsonValue v && v.TryGetValue<string>(out var reference) && reference.StartsWith(Schemas, StringComparison.Ordinal))
                    {
                        yield return reference[Schemas.Length..];
                    }
                    else
                    {
                        foreach (var inner in SchemaRefs(value))
                        {
                            yield return inner;
                        }
                    }
                }

                break;
            case JsonArray a:
                foreach (var item in a)
                {
                    foreach (var inner in SchemaRefs(item))
                    {
                        yield return inner;
                    }
                }

                break;
        }
    }

    private static IEnumerable<JsonNode> MediaSchemas(JsonNode? holder)
    {
        foreach (var (_, media) in holder?["content"] as JsonObject ?? [])
        {
            if (media?["schema"] is { } schema)
            {
                yield return schema;
            }
        }
    }

    private static void RemoveExtension(JsonNode? node, string name)
    {
        switch (node)
        {
            case JsonObject o:
                o.Remove(name);
                foreach (var (_, value) in o)
                {
                    RemoveExtension(value, name);
                }

                break;
            case JsonArray a:
                foreach (var item in a)
                {
                    RemoveExtension(item, name);
                }

                break;
        }
    }

    private static JsonObject Child(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject existing)
        {
            return existing;
        }

        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    private static JsonObject Reference(string schema) => new() { ["$ref"] = Schemas + schema };

    private static JsonObject Header(string description, string type, bool required = false)
    {
        var header = new JsonObject { ["description"] = description };
        if (required)
        {
            header["required"] = true;
        }

        header["schema"] = new JsonObject { ["type"] = type };
        return header;
    }

    private static JsonObject HeaderRefs(IEnumerable<string> names)
    {
        var headers = new JsonObject();
        foreach (var name in names)
        {
            // A component named <header>Optional describes the same header where it may be absent (spec 0045).
            var header = name.EndsWith(OptionalSuffix, StringComparison.Ordinal) ? name[..^OptionalSuffix.Length] : name;
            headers[header] = new JsonObject { ["$ref"] = "#/components/headers/" + name };
        }

        return headers;
    }

    private static JsonObject ProblemContent() => new()
    {
        ["application/problem+json"] = new JsonObject { ["schema"] = Reference("Problem") },
    };

    [GeneratedRegex("^\\^([a-z]{3})_\\[0-9a-hjkmnp-tv-z\\]\\{26\\}\\$\\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
}
