using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.DryRun;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Infrastructure.Api.Contract;

/// <summary>
/// The document transformer (spec 0007, "OpenAPI rules"): the info block, the one server entry with its variable, and
/// the three shared schemas. The shared headers, parameters and responses are added on the JSON tree by
/// <see cref="ContractPostPass"/>, which also fills in each operation's tags.
/// </summary>
internal sealed class ContractDocumentTransformer(IOptions<JsonOptions> json, SchemaNames names) : IOpenApiDocumentTransformer
{
    /// <summary>A temporary extension on a shared component, so the post pass can replace its inline copies with a reference.</summary>
    internal const string SharedExtension = "x-orvano-shared";

    private static readonly Type[] SharedRoots = [typeof(Problem), typeof(FieldError), typeof(DryRunResult)];

    public async Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        document.Info = new OpenApiInfo
        {
            Title = ContractDocument.Title,
            Version = ContractDocument.Version,
            Description = ContractDocument.Description,
        };

        // The whole list is replaced: in Development the framework adds the server's own addresses.
        document.Servers =
        [
            new OpenApiServer
            {
                Url = ContractDocument.ServerUrl,
                Variables = new Dictionary<string, OpenApiServerVariable>
                {
                    [ContractDocument.ServerVariable] = new()
                    {
                        Default = ContractDocument.ServerVariableDefault,
                        Description = ContractDocument.ServerVariableDescription,
                    },
                },
            },
        ];

        // The shared schemas and every named type they reach, each as its own component.
        foreach (var (name, type) in Closure(SharedRoots))
        {
            if (document.Components?.Schemas?.ContainsKey(name) == true)
            {
                continue;
            }

            var schema = await context.GetOrCreateSchemaAsync(type, null, cancellationToken).ConfigureAwait(false);
            schema.Extensions ??= new Dictionary<string, IOpenApiExtension>();
            schema.Extensions[SharedExtension] = new JsonNodeExtension(JsonValue.Create(true));
            document.AddComponent<IOpenApiSchema>(name, schema);
        }
    }

    private List<(string Name, Type Type)> Closure(IEnumerable<Type> roots)
    {
        var options = json.Value.SerializerOptions;
        var found = new List<(string, Type)>();
        var seen = new HashSet<Type>();
        var queue = new Queue<Type>(roots);
        while (queue.TryDequeue(out var next))
        {
            var type = Nullable.GetUnderlyingType(next) ?? next;
            if (!seen.Add(type))
            {
                continue;
            }

            var info = options.GetTypeInfo(type);
            if (names.Create(info) is { } name)
            {
                found.Add((name, type));
            }

            if (info.ElementType is { } element)
            {
                queue.Enqueue(element);
            }

            if (info.Kind == JsonTypeInfoKind.Object)
            {
                foreach (var property in info.Properties)
                {
                    queue.Enqueue(property.PropertyType);
                }
            }
        }

        return found;
    }
}

/// <summary>
/// The operation transformer (spec 0007, "OpenAPI rules", "The hint block"): the operation ID, the hint block and the
/// declared errors, all from endpoint metadata. An endpoint with no name, or a name that breaks the grammar, gets no
/// operation ID and no hint block; the convention check reports it. It never throws for a badly declared endpoint.
/// </summary>
internal sealed class ContractOperationTransformer : IOpenApiOperationTransformer
{
    /// <summary>A temporary extension: the declared codes grouped by status. <see cref="ContractPostPass"/> turns it into responses.</summary>
    internal const string ErrorStatusesExtension = "x-orvano-error-statuses";

    /// <summary>A temporary extension: the endpoint is marked <c>AllowAnonymous</c>. <see cref="ContractPostPass"/> turns it into <c>security: []</c>.</summary>
    internal const string AnonymousExtension = "x-orvano-anonymous";

    /// <summary>A temporary extension: the endpoint is marked <c>AllowsGuests</c> (spec 0030). <see cref="ContractPostPass"/> turns it into <c>security: [{}, {"bearer": []}]</c>.</summary>
    internal const string GuestsExtension = "x-orvano-guests";

    /// <summary>The lowest role that may call the operation (spec 0011). Kept in the contract.</summary>
    internal const string RoleExtension = "x-orvano-role";

    /// <summary>A temporary extension: the endpoint is marked <c>RequiresProject</c>. <see cref="ContractPostPass"/> turns it into the required <c>Orvano-Project</c> header.</summary>
    internal const string ProjectExtension = "x-orvano-project";

    /// <summary>A temporary extension: a <c>management</c> endpoint a CLI login may not call (spec 0031). <see cref="ContractPostPass"/> then lists only the session scheme.</summary>
    internal const string ConsoleOnlyExtension = "x-orvano-console-only";

    /// <summary>A temporary extension: the endpoint ignores <c>Idempotency-Key</c> (spec 0016). <see cref="ContractPostPass"/> then lists no such header.</summary>
    internal const string IgnoresIdempotencyExtension = "x-orvano-ignores-idempotency";

    /// <summary>Set on an operation whose <c>201</c> sends no <c>Location</c> (spec 0032); the post pass removes it.</summary>
    internal const string WithoutLocationExtension = "x-orvano-without-location";

    /// <summary>Set on an operation that upgrades to a WebSocket and answers <c>101</c> (spec 0042). Kept in the contract.</summary>
    internal const string WebSocketExtension = "x-orvano-websocket";

    internal const string UrlExtension = "x-orvano-url";

    /// <summary>Set on a tus 1.0.0 operation (spec 0045): its headers are its interface and no SDK method wraps it. Kept in the contract.</summary>
    internal const string TusExtension = "x-orvano-tus";

    /// <summary>The scope a key needs to call the operation, or <c>none</c> (spec 0013). Kept in the contract.</summary>
    internal const string ScopeExtension = "x-orvano-scope";

    /// <summary>The scope an agent token needs to call this <c>management</c> operation, or <c>none</c> (spec 0033). Kept in the contract.</summary>
    internal const string AgentScopeExtension = "x-orvano-agent-scope";

    /// <summary>The MCP tool the operation is (spec 0035). Kept in the contract.</summary>
    internal const string McpExtension = Orvano.Wire.Mcp.McpTools.Extension;

    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        var description = context.Description;
        var metadata = description.ActionDescriptor.EndpointMetadata;
        var method = description.HttpMethod ?? "";

        // The framework tags each operation with the application name. Tags come from the group, on the tree.
        operation.Tags = null;
        operation.Extensions ??= new Dictionary<string, IOpenApiExtension>();
        if (metadata.OfType<Microsoft.AspNetCore.Authorization.IAllowAnonymous>().Any())
        {
            operation.Extensions[AnonymousExtension] = new JsonNodeExtension(JsonValue.Create(true));
        }

        if (metadata.OfType<Access.AllowsGuestsMetadata>().Any())
        {
            operation.Extensions[GuestsExtension] = new JsonNodeExtension(JsonValue.Create(true));
        }

        // Spec 0011: the lowest role that may call it, so agents and the CLI read the same rule the server enforces.
        if (metadata.OfType<Access.RequiresRoleMetadata>().LastOrDefault() is { } required)
        {
            operation.Extensions[RoleExtension] = new JsonNodeExtension(JsonValue.Create(Access.ApiRoles.ToName(required.Role)));
        }

        // Spec 0012: the call acts in the project the Orvano-Project header names.
        if (metadata.OfType<Access.RequiresProjectMetadata>().Any())
        {
            operation.Extensions[ProjectExtension] = new JsonNodeExtension(JsonValue.Create(true));
        }

        // Spec 0031: a CLI login may call every management endpoint but the console's own session ones, and from spec 0063
        // none marked .RefusesCliLogin().
        if ((metadata.OfType<Access.RequiresSessionMetadata>().Any() && !metadata.OfType<Access.AllowsCliLoginMetadata>().Any())
            || metadata.OfType<Access.RefusesCliLoginMetadata>().Any())
        {
            operation.Extensions[ConsoleOnlyExtension] = new JsonNodeExtension(JsonValue.Create(true));
        }

        // Spec 0016: refresh accepts and ignores Idempotency-Key, so the contract does not offer it.
        if (metadata.OfType<Conventions.IgnoresIdempotencyKeyMetadata>().Any())
        {
            operation.Extensions[IgnoresIdempotencyExtension] = new JsonNodeExtension(JsonValue.Create(true));
        }

        if (metadata.OfType<Conventions.WithoutLocationMetadata>().Any())
        {
            operation.Extensions[WithoutLocationExtension] = new JsonNodeExtension(JsonValue.Create(true));
        }

        if (metadata.OfType<Conventions.WebSocketMetadata>().Any())
        {
            operation.Extensions[WebSocketExtension] = new JsonNodeExtension(JsonValue.Create(true));
        }

        if (metadata.OfType<Conventions.TusMetadata>().Any())
        {
            operation.Extensions[TusExtension] = new JsonNodeExtension(JsonValue.Create(true));
        }

        if (metadata.OfType<Conventions.ServedByUrlMetadata>().Any())
        {
            operation.Extensions[UrlExtension] = new JsonNodeExtension(JsonValue.Create(true));
        }

        // Spec 0013 and 0016: a refused key or access token answers its own code on any operation that needs a caller,
        // and a key's or token's project on a client or server operation that acts in a project can mismatch the header.
        var declared = metadata.OfType<DeclaredErrorsMetadata>().SelectMany(m => m.Errors).ToList();
        var anonymous = metadata.OfType<Microsoft.AspNetCore.Authorization.IAllowAnonymous>().Any();
        var keySurface = metadata.OfType<SurfaceMetadata>().LastOrDefault()?.Surface is Orvano.Wire.Api.ApiSurface.Client or Orvano.Wire.Api.ApiSurface.Server;
        if (!anonymous)
        {
            declared.AddRange(Access.CredentialErrors.Refusals);
            if (keySurface && metadata.OfType<Access.RequiresProjectMetadata>().Any())
            {
                declared.Add(Access.CredentialErrors.ProjectMismatch);
            }
        }

        // Spec 0026: a client or server operation in a project may carry a forwarding key, refused with these codes even
        // when the operation is anonymous.
        if (keySurface && metadata.OfType<Access.RequiresProjectMetadata>().Any())
        {
            declared.AddRange(Access.CredentialErrors.ForwardingRefusals);
        }

        // Spec 0013: the one scope a key needs, or none (any live key).
        if (!anonymous && keySurface && Access.ScopeConventions.ContractValueOf([.. metadata]) is { } scope)
        {
            operation.Extensions[ScopeExtension] = new JsonNodeExtension(JsonValue.Create(scope));
        }

        // Spec 0033: the scope an agent token needs on a management operation open to agents, or none.
        var agentScope = anonymous ? null : Access.AgentConventions.ContractValueOf([.. metadata]);
        if (agentScope is not null)
        {
            operation.Extensions[AgentScopeExtension] = new JsonNodeExtension(JsonValue.Create(agentScope));

            // An agent token acts in its own project, so an Orvano-Project header naming another one is refused (AC-12).
            declared.Add(Access.CredentialErrors.ProjectMismatch);
        }

        // Spec 0035: the operation is an MCP tool. read_only and idempotent follow the method; all three flags are always written.
        if (metadata.OfType<Conventions.McpToolMetadata>().LastOrDefault() is { } tool)
        {
            var isGet = string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase);
            var mark = new JsonObject
            {
                ["tool"] = tool.Name,
                ["title"] = tool.Title,
                ["description"] = tool.Description,
                ["read_only"] = isGet,
                ["destructive"] = tool.Destructive,
                ["idempotent"] = isGet,
            };
            if (metadata.OfType<Conventions.SecretWithheldFromAgentsMetadata>().Any())
            {
                // Spec 0067, AC-9: a secret response tool only when the agent's answer leaves the secret out.
                mark["secret_withheld"] = true;
            }

            operation.Extensions[McpExtension] = new JsonNodeExtension(mark);
        }

        // Spec 0033: a change an agent token can reach may meet its issuer's viewer role or its dry run only flag.
        if (!anonymous && Orvano.Infrastructure.Api.ApiPaths.IsMutating(method.ToUpperInvariant()) && (keySurface || agentScope is not null)
            && !metadata.OfType<Access.AgentSelfRevokeMetadata>().Any())
        {
            declared.Add(Access.AccessErrors.RoleRequired);
            declared.Add(Access.AccessErrors.AgentTokenDryRunOnly);
        }

        var errors = declared
            .GroupBy(e => e.Code, StringComparer.Ordinal).Select(g => g.First())
            .OrderBy(e => e.Code, StringComparer.Ordinal).ToList();
        if (errors.Count > 0)
        {
            operation.Extensions["x-orvano-errors"] = new JsonNodeExtension(new JsonArray([.. errors.Select(e => JsonValue.Create(e.Code))]));
            var statuses = new JsonObject();
            foreach (var byStatus in errors.GroupBy(e => e.Status).OrderBy(g => g.Key))
            {
                statuses[byStatus.Key.ToString(System.Globalization.CultureInfo.InvariantCulture)] = string.Join(", ", byStatus.Select(e => e.Code));
            }

            operation.Extensions[ErrorStatusesExtension] = new JsonNodeExtension(statuses);
        }

        // Any parameter the framework described for a PageRequest argument goes: Limit and Cursor replace it on the tree.
        var paged = description.ParameterDescriptions.Where(p => p.Type == typeof(PageRequest)).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        if (paged.Count > 0 && operation.Parameters is { } parameters)
        {
            foreach (var parameter in parameters.Where(p => p.Name is not null && paged.Contains(p.Name)).ToList())
            {
                parameters.Remove(parameter);
            }
        }

        // Spec 0014: a parameter that binds itself from several query parameters is replaced by the ones it reads.
        if (metadata.OfType<QueryParametersMetadata>().LastOrDefault() is { } query)
        {
            var bound = description.ParameterDescriptions.Where(p => p.Type == query.BoundBy).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            operation.Parameters ??= [];
            foreach (var parameter in operation.Parameters.Where(p => p.Name is not null && bound.Contains(p.Name)).ToList())
            {
                operation.Parameters.Remove(parameter);
            }

            foreach (var parameter in query.Parameters)
            {
                var integer = parameter.Minimum is not null || parameter.Maximum is not null;
                var schema = new OpenApiSchema
                {
                    Type = integer ? JsonSchemaType.Integer : JsonSchemaType.String,
                    Format = integer ? "int32" : parameter.Format,
                    Pattern = integer ? null : parameter.Pattern,
                    MaxLength = integer ? null : parameter.MaxLength,
                    Minimum = parameter.Minimum?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Maximum = parameter.Maximum?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                };
                if (parameter.Values is { } values)
                {
                    schema.Enum = [.. values.Select(v => (JsonNode)JsonValue.Create(v))];
                }

                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = parameter.Name,
                    In = ParameterLocation.Query,
                    Description = parameter.Description,
                    Required = parameter.Required,
                    Schema = schema,
                });
            }
        }

        var name = metadata.OfType<IEndpointNameMetadata>().LastOrDefault()?.EndpointName;
        if (!OperationIds.IsValid(name))
        {
            operation.OperationId = null;
            return Task.CompletedTask;
        }

        operation.OperationId = name;
        var (group, sdkMethod) = OperationIds.Split(name!);
        var surface = metadata.OfType<SurfaceMetadata>().LastOrDefault()?.Surface;
        var mutating = ApiPaths.IsMutating(method);
        operation.Extensions["x-orvano-sdk"] = new JsonNodeExtension(new JsonObject
        {
            ["group"] = group,
            ["method"] = sdkMethod,
            ["surface"] = surface?.ToString().ToLowerInvariant(),
            ["pagination"] = paged.Count > 0 || HasPageRequest(metadata) ? "cursor" : "none",
            ["idempotency_key"] = mutating && !metadata.OfType<Conventions.IgnoresIdempotencyKeyMetadata>().Any(),
            ["dry_run"] = mutating,
            ["secret_response"] = metadata.OfType<SecretResponseMetadata>().Any(),
        });
        return Task.CompletedTask;
    }

    private static bool HasPageRequest(IList<object> metadata) =>
        metadata.OfType<MethodInfo>().LastOrDefault()?.GetParameters().Any(p => p.ParameterType == typeof(PageRequest)) == true;
}

/// <summary>
/// The schema transformer (spec 0007, "Schemas"): ID patterns, the <see cref="Optional{T}"/> swap, and the omit null
/// marking that <see cref="ContractPostPass"/> reads and removes.
/// </summary>
internal sealed class ContractSchemaTransformer : IOpenApiSchemaTransformer
{
    /// <summary>A temporary extension on an object schema: the properties the server leaves out when they are null.</summary>
    internal const string OmitNullExtension = "x-orvano-omit-null";

    /// <summary>A temporary extension on a <see cref="FreeFormObjectAttribute"/> schema, which the post pass turns into <c>additionalProperties: true</c>.</summary>
    internal const string FreeFormExtension = "x-orvano-free-form";

    private static readonly NullabilityInfoContext Nullability = new();

    public async Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        if (context.JsonPropertyInfo is { } property && Optional.InnerType(property.PropertyType) is { } inner)
        {
            // Spec 0017: a secret that null removes (the SMTP password) is a nullable write only password string, inline,
            // since a shared reference cannot carry null.
            if (inner == typeof(SecretValue) && property.AttributeProvider is PropertyInfo secret
                && Nullability.Create(secret).GenericTypeArguments is [{ ReadState: NullabilityState.Nullable }])
            {
                schema.Type = JsonSchemaType.String | JsonSchemaType.Null;
                schema.Format = "password";
                schema.WriteOnly = true;
                schema.Metadata?.Remove("x-schema-id");
                return;
            }

            var created = await context.GetOrCreateSchemaAsync(inner, null, cancellationToken).ConfigureAwait(false);

            // Spec 0026: a nested object that null resets (a group of settings) stays its shared component, and the
            // property is oneOf null or a reference to it, the shape of a nullable ID.
            if (!inner.IsValueType && created.Type is { } objectType && objectType.HasFlag(JsonSchemaType.Object)
                && property.AttributeProvider is PropertyInfo group
                && Nullability.Create(group).GenericTypeArguments is [{ ReadState: NullabilityState.Nullable }])
            {
                schema.Type = null;
                schema.Properties = null;
                schema.Required = null;
                schema.AdditionalProperties = null;
                schema.OneOf = [new OpenApiSchema { Type = JsonSchemaType.Null }, created];
                schema.Metadata?.Remove("x-schema-id");
                return;
            }

            WireSchemaRules.CopyInto(created, schema);

            // Spec 0041: a nullable ID that null clears (a file's owner) says so, and the post pass names it oneOf
            // null or the ID's reference, the shape an answer's nullable ID has.
            if (Nullable.GetUnderlyingType(inner) is { } underlying && OrvanoId.FindByType(underlying) is { } idKind)
            {
                schema.Type = JsonSchemaType.String | JsonSchemaType.Null;
                schema.Format = null;
                schema.Pattern = WireSchemaRules.IdPattern(idKind.Prefix);
                schema.Metadata?.Remove("x-schema-id");
                return;
            }

            if (!inner.IsValueType && property.AttributeProvider is PropertyInfo member && schema.Type is { } type
                && Nullability.Create(member).GenericTypeArguments is [{ ReadState: NullabilityState.Nullable }])
            {
                schema.Type = type | JsonSchemaType.Null;
            }

            return;
        }

        // Spec 0013: the scope list as the enum of a request's scopes (the create of a key). Answers keep a plain string array.
        if (context.JsonPropertyInfo?.AttributeProvider is PropertyInfo scoped && scoped.GetCustomAttribute<Access.ScopeListAttribute>() is not null)
        {
            schema.Items = new OpenApiSchema
            {
                Type = JsonSchemaType.String,
                Enum = [.. Orvano.Wire.Api.ApiScopes.All.Select(s => (System.Text.Json.Nodes.JsonNode)JsonValue.Create(s)!)],
            };
            return;
        }

        // Spec 0033: the agent scope list as the enum of an agent token create's scopes.
        if (context.JsonPropertyInfo?.AttributeProvider is PropertyInfo agentScoped && agentScoped.GetCustomAttribute<Access.AgentScopeListAttribute>() is not null)
        {
            schema.Items = new OpenApiSchema
            {
                Type = JsonSchemaType.String,
                Enum = [.. Orvano.Wire.Api.AgentScopes.All.Select(s => (System.Text.Json.Nodes.JsonNode)JsonValue.Create(s)!)],
            };
            return;
        }

        // Spec 0094, AC-3: a request's string field the server takes only these values of, exported as their enum, while
        // the answer's field stays a plain string so a client meets a later value without failing.
        if (context.JsonPropertyInfo?.AttributeProvider is PropertyInfo enumerated && enumerated.GetCustomAttribute<ContractEnumAttribute>() is { } allowed)
        {
            schema.Enum = [.. allowed.Values.Select(v => (System.Text.Json.Nodes.JsonNode)JsonValue.Create(v)!)];
            return;
        }

        // Spec 0039: a grid of text cells where a cell may be null (the SQL console's rows); the framework drops the
        // nullability of a generic argument.
        if (context.JsonPropertyInfo?.AttributeProvider is PropertyInfo grid && grid.GetCustomAttribute<NullableCellsAttribute>() is not null)
        {
            schema.Type = JsonSchemaType.Array;
            schema.Items = new OpenApiSchema
            {
                Type = JsonSchemaType.Array,
                Items = new OpenApiSchema { Type = JsonSchemaType.String | JsonSchemaType.Null },
            };
            return;
        }

        var info = context.JsonTypeInfo;

        // Spec 0032: a list of free form objects (rows) refers to their named schema; the framework drops a converter
        // type's items.
        if (info.Kind == JsonTypeInfoKind.Enumerable && info.ElementType is { } element && element.GetCustomAttribute<FreeFormObjectAttribute>() is not null)
        {
            schema.Items = await context.GetOrCreateSchemaAsync(element, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Spec 0054: a list of IDs (a send's users); the framework drops a converter type's items, and the post pass
        // names the ID.
        if (info.Kind == JsonTypeInfoKind.Enumerable && info.ElementType is { } idElement && OrvanoId.FindByType(idElement) is { } listed)
        {
            schema.Items = new OpenApiSchema { Type = JsonSchemaType.String, Pattern = WireSchemaRules.IdPattern(listed.Prefix) };
            return;
        }

        // Spec 0032: an object whose keys are data (a row's columns), not a fixed set of properties.
        if (info.Type.GetCustomAttribute<FreeFormObjectAttribute>() is not null)
        {
            schema.Type = JsonSchemaType.Object;
            schema.Properties = null;
            schema.Required = null;
            schema.AdditionalProperties = null;
            schema.Extensions ??= new Dictionary<string, IOpenApiExtension>();
            schema.Extensions[FreeFormExtension] = new JsonNodeExtension(JsonValue.Create(true)!);
            return;
        }

        // Spec 0009: a secret is a write only password string; its converter hides it from the framework.
        if (info.Type == typeof(SecretValue))
        {
            schema.Type = JsonSchemaType.String;
            schema.Format = "password";
            schema.WriteOnly = true;
            schema.Properties = null;
            return;
        }

        if (OrvanoId.FindByType(info.Type) is { } kind)
        {
            // Always a plain string: an ID is a shared component, and a nullable property already wraps its reference in
            // a oneOf with null (spec 0014 brought the first nullable IDs into an answer).
            schema.Type = JsonSchemaType.String;
            schema.Format = null;
            schema.Pattern = WireSchemaRules.IdPattern(kind.Prefix);
            return;
        }

        // A timestamp has a custom converter, so the framework knows only its format.
        var plain = Nullable.GetUnderlyingType(info.Type) ?? info.Type;
        if (plain == typeof(DateTimeOffset))
        {
            schema.Type = plain == info.Type ? JsonSchemaType.String : JsonSchemaType.String | JsonSchemaType.Null;
            schema.Format = "date-time";
            return;
        }

        if (plain.IsEnum && schema.Enum is { Count: > 0 } && schema.Type is null)
        {
            schema.Type = JsonSchemaType.String;
        }

        if (info.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }

        var omitted = new JsonArray();
        foreach (var member in info.Properties)
        {
            if (Optional.InnerType(member.PropertyType) is not null)
            {
                schema.Required?.Remove(member.Name);
            }

            if (WireSchemaRules.IsOmittedWhenNull(member))
            {
                omitted.Add(member.Name);
            }
        }

        if (omitted.Count > 0)
        {
            schema.Extensions ??= new Dictionary<string, IOpenApiExtension>();
            schema.Extensions[OmitNullExtension] = new JsonNodeExtension(omitted);
        }
    }
}

/// <summary>
/// Schema names (spec 0007, "Names"): the framework's default, except an ID type, which gets its C# name, and
/// <c>Page&lt;T&gt;</c>, which gets <c>&lt;T&gt;Page</c>. A second type asking for a taken name throws.
/// </summary>
internal sealed class SchemaNames
{
    private readonly Dictionary<string, Type> _taken = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public string? Create(JsonTypeInfo info)
    {
        var type = Nullable.GetUnderlyingType(info.Type) ?? info.Type;
        string? name;
        if (type == typeof(System.Text.Json.JsonElement))
        {
            return null;
        }

        if (OrvanoId.FindByType(type) is not null || type.GetCustomAttribute<FreeFormObjectAttribute>() is not null)
        {
            name = type.Name;
        }
        else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Page<>))
        {
            name = type.GetGenericArguments()[0].Name + "Page";
        }
        else
        {
            name = OpenApiOptions.CreateDefaultSchemaReferenceId(info);
        }

        if (name is null)
        {
            return null;
        }

        lock (_lock)
        {
            if (_taken.TryGetValue(name, out var existing) && existing != type)
            {
                throw new InvalidOperationException($"Two types are both named '{name}' ({existing.FullName} and {type.FullName}). Rename one.");
            }

            _taken[name] = type;
        }

        return name;
    }
}

/// <summary>The operation ID grammar: <c>&lt;group&gt;.&lt;method&gt;</c>, both parts lowercase snake_case.</summary>
internal static partial class OperationIds
{
    public static bool IsValid(string? id) => id is not null && Grammar().IsMatch(id);

    public static (string Group, string Method) Split(string id)
    {
        var dot = id.IndexOf('.', StringComparison.Ordinal);
        return (id[..dot], id[(dot + 1)..]);
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z][a-z0-9_]*\\.[a-z][a-z0-9_]*\\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex Grammar();
}

/// <summary>Reads a property's <c>JsonIgnore</c> condition.</summary>
internal static partial class WireSchemaRules
{
    public static bool IsOmittedWhenNull(JsonPropertyInfo property) =>
        property.AttributeProvider?.GetCustomAttributes(typeof(JsonIgnoreAttribute), inherit: true)
            .OfType<JsonIgnoreAttribute>().Any(a => a.Condition == JsonIgnoreCondition.WhenWritingNull) == true;
}
