using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orvano.Wire.Mcp;

/// <summary>
/// The HTTP request one tool call becomes (spec 0035, AC-7 and "Argument and header rules"): the method, the path, the
/// query, the JSON body, and whether to send <c>Orvano-Dry-Run: true</c> and an <c>Idempotency-Key</c>.
/// </summary>
/// <param name="Operation">The contract operation the request is for, such as <c>schema.get</c>.</param>
/// <param name="Method">The HTTP method, upper case.</param>
/// <param name="Path">The path under <c>/v1</c> with each path argument put in as it is (never escaped, never parsed): the rules refuse any value that could add a segment.</param>
/// <param name="Query">The query parameters in the contract's order, each value as text, not yet encoded.</param>
/// <param name="Body">The JSON body in the contract's property order, or null when the operation takes none.</param>
/// <param name="DryRun">Send <c>Orvano-Dry-Run: true</c>.</param>
/// <param name="IdempotencyKey">The <c>Idempotency-Key</c> to send, or null.</param>
public sealed record McpToolRequest(
    string Operation,
    string Method,
    string Path,
    IReadOnlyList<KeyValuePair<string, string>> Query,
    JsonObject? Body,
    bool DryRun,
    string? IdempotencyKey)
{
    /// <summary>The path with each segment escaped and the query encoded, for a client that sends the request over HTTP.</summary>
    public string PathAndQuery
    {
        get
        {
            var text = new StringBuilder(string.Join('/', Path.Split('/').Select(Uri.EscapeDataString)));
            for (var i = 0; i < Query.Count; i++)
            {
                text.Append(i == 0 ? '?' : '&').Append(Uri.EscapeDataString(Query[i].Key)).Append('=').Append(Uri.EscapeDataString(Query[i].Value));
            }

            return text.ToString();
        }
    }

    /// <summary>
    /// Builds the request from the call's arguments, or answers one line per argument that breaks a rule (the tool error
    /// <c>mcp.argument_invalid</c>). Nothing about the request is guessed: an argument the shape does not name is refused,
    /// never dropped.
    /// </summary>
    public static (McpToolRequest? Request, IReadOnlyList<string> Problems) Build(McpToolShape tool, IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        ArgumentNullException.ThrowIfNull(tool);
        arguments ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var problems = new List<string>();
        var known = new HashSet<string>(tool.PathArguments.Concat(tool.QueryArguments).Concat(tool.BodyArguments), StringComparer.Ordinal);
        if (tool.DryRun)
        {
            known.Add(McpTools.DryRunArgument);
        }

        if (tool.IdempotencyKey)
        {
            known.Add(McpTools.IdempotencyKeyArgument);
        }

        foreach (var name in arguments.Keys.Where(k => !known.Contains(k)).Order(StringComparer.Ordinal))
        {
            problems.Add($"{name}: this tool takes no argument {name}.");
        }

        var missing = new HashSet<string>(StringComparer.Ordinal);
        if (tool.InputSchema["required"] is JsonArray required)
        {
            foreach (var name in required.OfType<JsonValue>().Select(v => v.GetValue<string>()))
            {
                if (!arguments.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
                {
                    problems.Add($"{name}: this argument is required.");
                    missing.Add(name);
                }
            }
        }

        var path = new StringBuilder();
        var template = tool.PathTemplate;
        var at = 0;
        while (at < template.Length)
        {
            var open = template.IndexOf('{', at);
            if (open < 0)
            {
                path.Append(template, at, template.Length - at);
                break;
            }

            var close = template.IndexOf('}', open);
            path.Append(template, at, open - at);
            var name = template[(open + 1)..close];
            if (!missing.Contains(name) && arguments.TryGetValue(name, out var value))
            {
                if (IsSafeSegment(value))
                {
                    path.Append(value.GetString());
                }
                else
                {
                    problems.Add($"{name}: send a non empty string that is not . or .. and holds no /, \\, ?, #, % or control character.");
                }
            }

            at = close + 1;
        }

        var query = new List<KeyValuePair<string, string>>();
        foreach (var name in tool.QueryArguments)
        {
            if (!arguments.TryGetValue(name, out var value) || missing.Contains(name))
            {
                continue;
            }

            if (Scalar(value) is { } text)
            {
                query.Add(new(name, text));
            }
            else
            {
                problems.Add($"{name}: send a string, a number or true or false.");
            }
        }

        JsonObject? body = null;
        if (tool.TakesBody)
        {
            body = [];
            foreach (var name in tool.BodyArguments)
            {
                if (arguments.TryGetValue(name, out var value))
                {
                    body[name] = JsonNode.Parse(value.GetRawText());
                }
            }
        }

        var dryRun = false;
        if (tool.DryRun && arguments.TryGetValue(McpTools.DryRunArgument, out var dry) && dry.ValueKind != JsonValueKind.Null)
        {
            if (dry.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                dryRun = dry.ValueKind == JsonValueKind.True;
            }
            else
            {
                problems.Add($"{McpTools.DryRunArgument}: send true or false.");
            }
        }

        string? key = null;
        if (tool.IdempotencyKey && arguments.TryGetValue(McpTools.IdempotencyKeyArgument, out var keyValue) && keyValue.ValueKind != JsonValueKind.Null)
        {
            key = keyValue.ValueKind == JsonValueKind.String ? keyValue.GetString() : null;
            if (key is not { Length: >= 1 and <= 255 } || key.Any(c => c is < ' ' or > '~'))
            {
                problems.Add($"{McpTools.IdempotencyKeyArgument}: send 1 to 255 printable ASCII characters.");
                key = null;
            }
        }

        if (problems.Count > 0)
        {
            return (null, problems);
        }

        return (new McpToolRequest(tool.OperationId, tool.Method, path.ToString(), query, body, dryRun, key), []);
    }

    /// <summary>A path argument: a non empty string, not <c>.</c> or <c>..</c>, with no character that could add or end a segment.</summary>
    private static bool IsSafeSegment(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text || text is "." or "..")
        {
            return false;
        }

        return !text.Any(c => c is '/' or '\\' or '?' or '#' or '%' || char.IsControl(c));
    }

    /// <summary>A string as is, a number as its JSON text (so no culture applies), a boolean as <c>true</c> or <c>false</c>; anything else is null.</summary>
    private static string? Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null,
    };
}
