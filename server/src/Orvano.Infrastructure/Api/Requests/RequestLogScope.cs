using System.Collections;

namespace Orvano.Infrastructure.Api.Requests;

/// <summary>
/// The log scope stage 2 opens for a request (spec 0093, AC-6): <c>request_id</c> always, <c>mcp_tool</c> for a request
/// the MCP server runs in process, and <c>project_id</c> once <see cref="RequestTelemetry.SetProject"/> knows it. The
/// scope reads its values when a line is written, so lines written after the project is known carry it. Kept on the
/// request's features so <see cref="RequestTelemetry"/> can fill the project.
/// </summary>
public sealed class RequestLogScope(string requestId, string? mcpTool) : IReadOnlyList<KeyValuePair<string, object?>>
{
    /// <summary>The request ID, as <c>Orvano-Request-Id</c> carries it.</summary>
    public string RequestId { get; } = requestId;

    /// <summary>The MCP tool that made the request, or <see langword="null"/>.</summary>
    public string? McpTool { get; } = mcpTool;

    /// <summary>The project's ID once resolved, else <see langword="null"/>.</summary>
    public string? ProjectId { get; set; }

    private KeyValuePair<string, object?>[] Items()
    {
        var items = new List<KeyValuePair<string, object?>>(3) { new("request_id", RequestId) };
        if (McpTool is not null)
        {
            items.Add(new("mcp_tool", McpTool));
        }

        if (ProjectId is not null)
        {
            items.Add(new("project_id", ProjectId));
        }

        return [.. items];
    }

    /// <inheritdoc />
    public int Count => Items().Length;

    /// <inheritdoc />
    public KeyValuePair<string, object?> this[int index] => Items()[index];

    /// <inheritdoc />
    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => ((IEnumerable<KeyValuePair<string, object?>>)Items()).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <inheritdoc />
    public override string ToString() => string.Join(", ", Items().Select(item => $"{item.Key}:{item.Value}"));
}
