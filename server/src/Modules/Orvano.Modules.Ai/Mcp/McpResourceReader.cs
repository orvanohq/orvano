using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Orvano.Infrastructure.Api.InProcess;
using Orvano.Infrastructure.Events;
using Orvano.Wire.Api;
using Orvano.Wire.Mcp;
using Orvano.Wire.Skills;

namespace Orvano.Modules.Ai.Mcp;

/// <summary>
/// The MCP resources (spec 0069, AC-2 to AC-7): each list and read runs as in process <c>/v1</c> <c>GET</c>s made as the
/// agent, so every check of the API applies; this class only maps their answers. Dynamic content passes
/// <see cref="McpRedaction"/>; nothing here writes.
/// </summary>
internal sealed partial class McpResourceReader(
    InProcessApi api,
    IOptionsMonitor<AiOptions> options,
    AiMetrics metrics,
    TimeProvider time,
    ILogger<McpResourceReader> logger)
{
    private static readonly HashSet<string> Deliverable = new(DeliverableEvents.All.Select(d => d.Type), StringComparer.Ordinal);

    /// <summary>
    /// <c>resources/list</c>: the fixed entries the token may read, then one entry per docs page (AC-2), then one per
    /// skill (spec 0078, AC-21).
    /// </summary>
    public async Task<ListResourcesResult> ListAsync(HttpContext outer, McpCallerState caller)
    {
        var resources = McpResources.Fixed([.. caller.Scopes]).Select(ToResource).ToList();
        using var timeout = Deadline();
        var answer = await GetAsync(outer, "doc.list", "/v1/docs", "", "resource:list", timeout.Token).ConfigureAwait(false);
        if (answer.Status == StatusCodes.Status200OK && !answer.Truncated && JsonNode.Parse(answer.Body) is JsonObject list)
        {
            foreach (var page in Objects(list["data"]).Take(McpResources.MaxDocEntries))
            {
                resources.Add(ToResource(McpResources.Doc(Text(page, "slug"), Text(page, "title"), Text(page, "description"))));
            }
        }

        var skills = await GetAsync(outer, "skill.list", "/v1/skills", "", "resource:list", timeout.Token).ConfigureAwait(false);
        if (skills.Status == StatusCodes.Status200OK && !skills.Truncated && JsonNode.Parse(skills.Body) is JsonObject skillList)
        {
            foreach (var skill in Objects(skillList["data"]))
            {
                resources.Add(ToResource(McpResources.Skill(Text(skill, "name"), Text(skill, "description"))));
            }
        }

        return new ListResourcesResult { Resources = resources };
    }

    /// <summary><c>resources/templates/list</c>: the docs page template (AC-2) and the skill template (spec 0078, AC-21).</summary>
    public static ListResourceTemplatesResult Templates() => new()
    {
        ResourceTemplates =
        [
            new ResourceTemplate
            {
                UriTemplate = McpResources.DatabaseSchemaTemplate,
                Name = "database_schema",
                Title = McpResources.DatabaseSchemaTemplateTitle,
                Description = McpResources.DatabaseSchemaTemplateDescription,
                MimeType = McpResources.Json,
            },
            new ResourceTemplate
            {
                UriTemplate = McpResources.DocsTemplate,
                Name = "docs",
                Title = McpResources.DocsTemplateTitle,
                Description = McpResources.DocsTemplateDescription,
                MimeType = McpResources.Markdown,
            },
            new ResourceTemplate
            {
                UriTemplate = McpResources.SkillsTemplate,
                Name = "skills",
                Title = McpResources.SkillsTemplateTitle,
                Description = McpResources.SkillsTemplateDescription,
                MimeType = McpResources.Markdown,
            },
        ],
    };

    /// <summary><c>resources/read</c> (AC-3 to AC-7). Throws <see cref="McpProtocolException"/> for every refusal.</summary>
    public async Task<ReadResourceResult> ReadAsync(HttpContext outer, McpCallerState caller, string? uri)
    {
        var started = time.GetTimestamp();
        var kind = "unknown";
        string? slug = null;
        var requestIds = new List<string>();
        try
        {
            if (!McpResourceUri.TryParse(uri, out var parsed))
            {
                throw new McpProtocolException(McpResources.UnknownMessage, McpErrorCode.ResourceNotFound);
            }

            kind = KindName(parsed.Kind);
            using var timeout = Deadline();
            var contents = parsed.Kind switch
            {
                McpResourceKind.Databases => await DatabasesAsync(outer, requestIds, timeout.Token).ConfigureAwait(false),
                McpResourceKind.DatabaseSchema => await SchemaAsync(outer, parsed.Slug!, requestIds, timeout.Token).ConfigureAwait(false),
                McpResourceKind.Events => await EventsAsync(outer, requestIds, timeout.Token).ConfigureAwait(false),
                McpResourceKind.Config => await ConfigAsync(outer, caller, requestIds, timeout.Token).ConfigureAwait(false),
                McpResourceKind.Skill => await SkillAsync(outer, parsed.Slug!, requestIds, timeout.Token).ConfigureAwait(false),
                _ => await DocAsync(outer, parsed.Slug!, requestIds, timeout.Token).ConfigureAwait(false),
            };
            if (parsed.Kind is McpResourceKind.Doc or McpResourceKind.Skill or McpResourceKind.DatabaseSchema)
            {
                slug = parsed.Slug;
            }

            Record(kind, "ok", null, slug, requestIds, started);
            return new ReadResourceResult { Contents = [new TextResourceContents { Uri = contents.Uri, MimeType = contents.MimeType, Text = contents.Text }] };
        }
        catch (McpProtocolException refused)
        {
            Record(kind, "refused", (int)refused.ErrorCode, null, requestIds, started);
            throw;
        }
#pragma warning disable CA1031 // Any other failure answers the one internal error, never its details.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogFailed(logger, exception, kind);
            Record(kind, "error", (int)McpErrorCode.InternalError, null, requestIds, started);
            throw new McpProtocolException(McpRefusals.InternalMessage, McpErrorCode.InternalError);
        }
    }

    private async Task<(string Uri, string MimeType, string Text)> DatabasesAsync(HttpContext outer, List<string> ids, CancellationToken cancellationToken)
    {
        var answer = await GetAsync(outer, "project_database.list", "/v1/db/databases", "?limit=100", "resource:databases", cancellationToken).ConfigureAwait(false);
        Track(ids, answer);
        McpRefusals.ThrowUnlessOk(answer);
        if (answer.Truncated)
        {
            throw new McpProtocolException(McpResources.DatabasesTooLargeMessage, McpErrorCode.InvalidRequest);
        }

        var body = JsonNode.Parse(answer.Body);
        McpRedaction.Scrub(body);
        return (McpResources.DatabasesUri, McpResources.Json, Json(body));
    }

    private async Task<(string Uri, string MimeType, string Text)> SchemaAsync(HttpContext outer, string database, List<string> ids, CancellationToken cancellationToken)
    {
        // Spec 0094, AC-22: a name off the grammar is never sent; it and a database the project lacks answer not found.
        if (!McpResources.IsDatabaseName(database))
        {
            throw new McpProtocolException(McpResources.MissingDatabaseMessage(database), McpErrorCode.ResourceNotFound);
        }

        var answer = await GetAsync(outer, "schema.get", $"/v1/db/{database}/schema", "", "resource:schema", cancellationToken).ConfigureAwait(false);
        Track(ids, answer);
        if (answer.Status == StatusCodes.Status404NotFound && McpRefusals.CodeOf(answer) == "db.database_not_found")
        {
            throw new McpProtocolException(McpResources.MissingDatabaseMessage(database), McpErrorCode.ResourceNotFound);
        }

        McpRefusals.ThrowUnlessOk(answer);
        if (answer.Truncated)
        {
            throw new McpProtocolException(McpResources.SchemaTooLargeMessage, McpErrorCode.InvalidRequest);
        }

        var body = JsonNode.Parse(answer.Body);
        McpRedaction.Scrub(body);
        return (McpResources.DatabaseSchemaUri(database), McpResources.Json, Json(body));
    }

    private async Task<(string Uri, string MimeType, string Text)> EventsAsync(HttpContext outer, List<string> ids, CancellationToken cancellationToken)
    {
        // The catalog is larger than a tool answer may be; it is static contract text, so it is read whole.
        var answer = await GetAsync(outer, "contract.get_events", "/v1/contract/events", "", "resource:events", cancellationToken, capped: false).ConfigureAwait(false);
        Track(ids, answer);
        McpRefusals.ThrowUnlessOk(answer);
        var catalog = JsonNode.Parse(answer.Body) as JsonObject ?? throw new InvalidOperationException("The event catalog is not a JSON object.");
        return (McpResources.EventsUri, McpResources.Json, Json(McpEvents.Build(catalog, Deliverable)));
    }

    private async Task<(string Uri, string MimeType, string Text)> SkillAsync(HttpContext outer, string name, List<string> ids, CancellationToken cancellationToken)
    {
        if (!SkillNames.IsValid(name))
        {
            throw new McpProtocolException(McpResources.MissingSkillMessage(name), McpErrorCode.ResourceNotFound);
        }

        var answer = await GetAsync(outer, "skill.get", "/v1/skills/" + name, "", "resource:skill", cancellationToken, capped: false).ConfigureAwait(false);
        Track(ids, answer);
        if (answer.Status == StatusCodes.Status404NotFound && McpRefusals.CodeOf(answer) == AiErrors.SkillNotFound.Code)
        {
            throw new McpProtocolException(McpResources.MissingSkillMessage(name), McpErrorCode.ResourceNotFound);
        }

        McpRefusals.ThrowUnlessOk(answer);
        var skill = JsonNode.Parse(answer.Body) as JsonObject ?? throw new InvalidOperationException("A skill is not a JSON object.");
        return (McpResources.SkillsPrefix + name, McpResources.Markdown, Text(skill, "markdown"));
    }

    private async Task<(string Uri, string MimeType, string Text)> DocAsync(HttpContext outer, string slug, List<string> ids, CancellationToken cancellationToken)
    {
        if (!McpResources.IsSlug(slug))
        {
            throw new McpProtocolException(McpResources.MissingDocMessage(slug), McpErrorCode.ResourceNotFound);
        }

        var answer = await GetAsync(outer, "doc.get", "/v1/docs/page", "?slug=" + Uri.EscapeDataString(slug), "resource:doc", cancellationToken, capped: false)
            .ConfigureAwait(false);
        Track(ids, answer);
        if (answer.Status == StatusCodes.Status404NotFound && McpRefusals.CodeOf(answer) == AiErrors.DocsPageNotFound.Code)
        {
            throw new McpProtocolException(McpResources.MissingDocMessage(slug), McpErrorCode.ResourceNotFound);
        }

        McpRefusals.ThrowUnlessOk(answer);
        var page = JsonNode.Parse(answer.Body) as JsonObject ?? throw new InvalidOperationException("A docs page is not a JSON object.");
        return (McpResources.DocsPrefix + slug, McpResources.Markdown, Text(page, "markdown"));
    }

    private async Task<(string Uri, string MimeType, string Text)> ConfigAsync(HttpContext outer, McpCallerState caller, List<string> ids, CancellationToken cancellationToken)
    {
        var settings = options.CurrentValue.Mcp;
        var projectId = caller.ProjectId ?? throw new InvalidOperationException("The /mcp gate sets the project before a handler runs.");
        var reads = new List<McpConfigRead>();
        foreach (var section in McpConfigDocument.Plan(projectId))
        {
            if (section.Scope is { } scope && !caller.Scopes.Contains(scope))
            {
                reads.Add(new McpConfigRead(section, null, McpConfigDocument.ScopeRequired));
                continue;
            }

            var answer = await GetAsync(outer, section.Operation, section.Path, cancellationToken).ConfigureAwait(false);
            Track(ids, answer);
            if (section.Required)
            {
                McpRefusals.ThrowUnlessOk(answer);
            }

            var read = Answered(section, answer);
            if (read.Body is { } page && page["data"] is JsonArray entries)
            {
                read = await CompleteAsync(outer, section, page, entries, ids, cancellationToken).ConfigureAwait(false);
            }

            reads.Add(read);
        }

        var document = McpConfigDocument.Build(reads, settings.MaxResultBytes);
        return (McpResources.ConfigUri, McpResources.Json, Json(document));
    }

    // A list entry the list does not answer whole (a template's bodies, a function's triggers) gets its own read, in
    // entry order; the section is omitted whole when any of them is refused, as orvano pull skips it (spec 0075).
    private async Task<McpConfigRead> CompleteAsync(HttpContext outer, McpConfigSection section, JsonObject page, JsonArray entries, List<string> ids,
        CancellationToken cancellationToken)
    {
        var completed = new JsonArray();
        foreach (var entry in entries.OfType<JsonObject>())
        {
            if (McpConfigDocument.EntryRead(section.Name, entry) is not { } next)
            {
                return new McpConfigRead(section, page, null);
            }

            var (operation, path) = next;
            var answer = await GetAsync(outer, operation, path, cancellationToken).ConfigureAwait(false);
            Track(ids, answer);
            var read = Answered(section, answer);
            if (read.Body is not { } body)
            {
                return read;
            }

            completed.Add((JsonNode)McpConfigDocument.Complete(section.Name, entry, body));
        }

        return new McpConfigRead(section, new JsonObject { ["data"] = completed, ["next_cursor"] = page["next_cursor"]?.DeepClone() }, null);
    }

    private static McpConfigRead Answered(McpConfigSection section, InProcessResponse answer) =>
        answer.Status != StatusCodes.Status200OK ? new McpConfigRead(section, null, McpRefusals.CodeOf(answer) ?? "internal.error")
            : answer.Truncated ? new McpConfigRead(section, null, McpConfigDocument.TooLarge)
            : new McpConfigRead(section, JsonNode.Parse(answer.Body) as JsonObject, null);

    private Task<InProcessResponse> GetAsync(HttpContext outer, string operation, string pathAndQuery, CancellationToken cancellationToken)
    {
        var mark = pathAndQuery.IndexOf('?', StringComparison.Ordinal);
        var query = mark >= 0 ? pathAndQuery[mark..] : "";
        var path = mark >= 0 ? pathAndQuery[..mark] : pathAndQuery;
        return GetAsync(outer, operation, path, query, "resource:config", cancellationToken);
    }

    private Task<InProcessResponse> GetAsync(HttpContext outer, string operation, string path, string query, string marker, CancellationToken cancellationToken, bool capped = true)
    {
        var request = new InProcessRequest(operation, HttpMethods.Get, new PathString(path), new QueryString(query.Length == 0 ? null : query), null,
            McpHeaders.For(outer), capped ? options.CurrentValue.Mcp.MaxResultBytes : null)
        {
            Features = new Dictionary<Type, object> { [typeof(McpToolCallFeature)] = new McpToolCallFeature(marker) },
        };
        return api.SendAsync(outer, request, cancellationToken);
    }

    // One deadline per list or read, on the host's clock (spec 0069, AC-4).
    private CancellationTokenSource Deadline() => new(options.CurrentValue.Mcp.ToolTimeout, time);

    private static void Track(List<string> ids, InProcessResponse answer)
    {
        if (answer.Headers.TryGetValue(ApiHeaders.RequestId, out var id))
        {
            ids.Add(id);
        }
    }

    private void Record(string kind, string outcome, int? code, string? slug, List<string> requestIds, long started)
    {
        metrics.ResourceRead(kind, outcome, time.GetElapsedTime(started));
        if (!logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        var codeText = code?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        var ids = string.Join(' ', requestIds);
        LogRead(logger, kind, outcome, codeText, slug ?? "", ids);
    }

    private static string KindName(McpResourceKind kind) => kind switch
    {
        McpResourceKind.Config => "config",
        McpResourceKind.Databases => "databases",
        McpResourceKind.DatabaseSchema => "schema",
        McpResourceKind.Events => "events",
        McpResourceKind.Skill => "skill",
        _ => "doc",
    };

    private static Resource ToResource(McpResourceEntry entry) => new()
    {
        Uri = entry.Uri,
        Name = entry.Name,
        Title = entry.Title,
        Description = entry.Description,
        MimeType = entry.MimeType,
    };

    private static IEnumerable<JsonObject> Objects(JsonNode? node) => (node as JsonArray ?? []).OfType<JsonObject>();

    private static string Text(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue(out string? text) ? text : "";

    private static string Json(JsonNode? node) => node?.ToJsonString(Indented) ?? "null";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [LoggerMessage(Level = LogLevel.Information, Message = "MCP resource {Resource} answered {Outcome} (code {Code}, page {Slug}, inner requests {InnerRequestIds})")]
    private static partial void LogRead(ILogger logger, string resource, string outcome, string code, string slug, string innerRequestIds);

    [LoggerMessage(Level = LogLevel.Error, Message = "MCP resource {Resource} failed before it could answer")]
    private static partial void LogFailed(ILogger logger, Exception exception, string resource);
}

/// <summary>How a refused in process read becomes a JSON-RPC error (spec 0069, "Refusals").</summary>
internal static class McpRefusals
{
    /// <summary>The one message of an internal failure.</summary>
    public const string InternalMessage = "Something went wrong on the server.";

    /// <summary>Throws <c>-32002</c> for a <c>404</c> and <c>-32600</c> for any other status but <c>200</c>.</summary>
    public static void ThrowUnlessOk(InProcessResponse answer)
    {
        if (answer.Status == StatusCodes.Status200OK)
        {
            return;
        }

        var problem = Parse(answer);
        var code = Field(problem, "code") ?? "internal.error";
        var parts = new[] { $"{code}:", Field(problem, "detail"), Field(problem, "hint") }.Where(p => !string.IsNullOrWhiteSpace(p));
        var message = string.Join(' ', parts);
        if (Field(problem, "request_id") is { } requestId)
        {
            message += $" (request {requestId})";
        }

        throw new McpProtocolException(McpRedaction.Text(message),
            answer.Status == StatusCodes.Status404NotFound ? McpErrorCode.ResourceNotFound : McpErrorCode.InvalidRequest);
    }

    /// <summary>The problem's <c>code</c>, or null.</summary>
    public static string? CodeOf(InProcessResponse answer) => Field(Parse(answer), "code");

    private static JsonObject? Parse(InProcessResponse answer)
    {
        if (answer.Truncated || answer.Body.Length == 0)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(Encoding.UTF8.GetString(answer.Body)) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Field(JsonObject? problem, string name) =>
        problem?[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}
