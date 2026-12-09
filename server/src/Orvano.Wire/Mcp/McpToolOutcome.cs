using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Wire.Errors;

namespace Orvano.Wire.Mcp;

/// <summary>The kind of a tool call's outcome, the <c>outcome</c> tag of <c>orvano.ai.mcp.tool_calls</c> (spec 0035, AC-15).</summary>
public enum McpOutcomeKind
{
    /// <summary>A <c>2xx</c> answer.</summary>
    Ok,

    /// <summary>A problem below 500 from the API, or an argument refusal of the MCP layer.</summary>
    Refused,

    /// <summary>A problem of 500 and up, a timeout, an answer that cannot be mapped, or a result over the cap.</summary>
    Error,
}

/// <summary>
/// What one tool call answers the agent (spec 0035, AC-8): whether it is an error, the one text block, and the
/// structured content. Built from the inner HTTP answer by <see cref="From"/>, or by the MCP layer itself for its own
/// refusals.
/// </summary>
/// <param name="IsError">The tool result's <c>isError</c>.</param>
/// <param name="Text">The one text block.</param>
/// <param name="Structured">The <c>structuredContent</c>: the body, or the problem object.</param>
/// <param name="Kind">The outcome for metrics and logs.</param>
/// <param name="Code">The problem code when there is one, for logs.</param>
public sealed record McpToolOutcome(bool IsError, string Text, JsonObject Structured, McpOutcomeKind Kind, string? Code)
{
    /// <summary>The text block of a <c>204</c>.</summary>
    public const string DoneText = "Done.";

    /// <summary>The line added when the answer is an idempotent replay.</summary>
    public const string ReplayedLine = "Replayed: this is the answer of an earlier call with the same idempotency_key.";

    /// <summary>
    /// The hints the MCP layer replaces (spec 0035, "Hint rewrites"): where the HTTP hint names a header or a command the
    /// agent does not use. Every other hint passes as written.
    /// </summary>
    public static IReadOnlyDictionary<string, string> HintRewrites { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["agent_token.dry_run_only"] = "Call the tool again with dry_run set to true.",
        ["agent.approval_required"] = "A person must apply this plan from the console or with orvano db migrate up. The approval queue will let agents request it.",
        ["idempotency.key_reused"] = "This idempotency_key was used with other arguments. Send a new key for a new call.",
        ["idempotency.in_progress"] = "The first call with this idempotency_key is still running. Call again with the same key in a moment.",
        ["db.plan_stale"] = "The schema changed after this plan. Call plan_migration again and apply the new plan.",
        ["project.mismatch"] = "Leave out the project: this token works only in its own project.",
    };

    /// <summary>
    /// Maps the inner HTTP answer to the tool result. <paramref name="headers"/> holds the answer's headers by name, any
    /// case; <paramref name="truncated"/> says the body was cut at the result cap, which only a read only tool sets.
    /// </summary>
    public static McpToolOutcome From(int status, string? contentType, IReadOnlyDictionary<string, string> headers, ReadOnlySpan<byte> body, bool truncated,
        string docsBaseUrl)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var requestId = Header(headers, "Orvano-Request-Id");
        if (truncated)
        {
            return Refused(McpErrors.ResultTooLarge, "The answer was larger than this server returns to an agent, so it was dropped.", [], requestId, docsBaseUrl,
                McpOutcomeKind.Error);
        }

        var json = contentType is not null && (contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("application/problem+json", StringComparison.OrdinalIgnoreCase));
        if (status is >= 200 and < 300)
        {
            if (status == 204 || body.IsEmpty)
            {
                return new McpToolOutcome(false, DoneText, [], McpOutcomeKind.Ok, null);
            }

            if (!json || Parse(body) is not { } node)
            {
                return Unmappable(status, requestId, docsBaseUrl);
            }

            var structured = node as JsonObject ?? new JsonObject { ["result"] = node };
            var text = new StringBuilder(node.ToJsonString());
            if (string.Equals(Header(headers, "Idempotency-Replayed"), "true", StringComparison.OrdinalIgnoreCase))
            {
                text.Append('\n').Append(ReplayedLine);
            }

            return new McpToolOutcome(false, text.ToString(), structured, McpOutcomeKind.Ok, null);
        }

        if (status >= 400 && json && Parse(body) is JsonObject problem && problem["code"] is JsonValue codeValue && codeValue.TryGetValue(out string? code))
        {
            if (problem["request_id"] is null && requestId is not null)
            {
                problem["request_id"] = requestId;
            }

            if (HintRewrites.TryGetValue(code, out var hint))
            {
                problem["hint"] = hint;
            }

            var text = new StringBuilder();
            text.Append(code).Append(": ").Append(Field(problem, "detail"));
            if (Field(problem, "hint") is { Length: > 0 } shownHint)
            {
                text.Append("\nHint: ").Append(shownHint);
            }

            if (problem["errors"] is JsonArray errors)
            {
                foreach (var error in errors.OfType<JsonObject>())
                {
                    text.Append('\n').Append(Field(error, "in")).Append('.').Append(Field(error, "field")).Append(": ").Append(Field(error, "detail"));
                }
            }

            if (Header(headers, "Retry-After") is { } retryAfter)
            {
                text.Append("\nRetry after: ").Append(retryAfter).Append(" s");
            }

            if (Field(problem, "request_id") is { } id)
            {
                text.Append("\nRequest ID: ").Append(id);
            }

            return new McpToolOutcome(true, text.ToString(), problem, status >= 500 ? McpOutcomeKind.Error : McpOutcomeKind.Refused, code);
        }

        return Unmappable(status, requestId, docsBaseUrl);
    }

    /// <summary>
    /// A refusal or error made by the MCP layer itself, shaped like a problem so the agent reads every tool error the same
    /// way. <paramref name="fields"/> are lines such as <c>table: send a non empty string.</c>, listed under <c>errors</c>
    /// with <c>in</c> <c>arguments</c>.
    /// </summary>
    public static McpToolOutcome Refused(ErrorDefinition definition, string detail, IReadOnlyList<string> fields, string? requestId, string docsBaseUrl,
        McpOutcomeKind kind = McpOutcomeKind.Refused, string? hint = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(fields);
        var problem = new JsonObject
        {
            ["type"] = definition.Type,
            ["title"] = definition.Title,
            ["status"] = definition.Status,
            ["code"] = definition.Code,
            ["detail"] = detail,
            ["hint"] = hint ?? definition.DefaultHint,
            ["docs_url"] = docsBaseUrl + (definition.DocsPath ?? "/docs/api/errors/#" + definition.Code),
            ["request_id"] = requestId,
        };
        var text = new StringBuilder().Append(definition.Code).Append(": ").Append(detail).Append("\nHint: ").Append(problem["hint"]!.GetValue<string>());
        if (fields.Count > 0)
        {
            var errors = new JsonArray();
            foreach (var line in fields)
            {
                var colon = line.IndexOf(':', StringComparison.Ordinal);
                errors.Add((JsonNode)new JsonObject
                {
                    ["in"] = "arguments",
                    ["field"] = colon > 0 ? line[..colon] : "",
                    ["code"] = "invalid",
                    ["detail"] = colon > 0 ? line[(colon + 1)..].Trim() : line,
                });
                text.Append("\narguments.").Append(line);
            }

            problem["errors"] = errors;
        }

        if (requestId is not null)
        {
            text.Append("\nRequest ID: ").Append(requestId);
        }

        return new McpToolOutcome(true, text.ToString(), problem, kind, definition.Code);
    }

    private static McpToolOutcome Unmappable(int status, string? requestId, string docsBaseUrl) =>
        Refused(PlatformErrors.InternalError, $"The API answered {status} in a form a tool cannot return.", [], requestId, docsBaseUrl, McpOutcomeKind.Error);

    private static JsonNode? Parse(ReadOnlySpan<byte> body)
    {
        try
        {
            return JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Header(IReadOnlyDictionary<string, string> headers, string name)
    {
        foreach (var (key, value) in headers)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    private static string? Field(JsonObject obj, string property) =>
        obj[property] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}
