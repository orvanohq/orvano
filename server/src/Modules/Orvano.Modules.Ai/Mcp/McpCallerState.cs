using System.Text.Json.Nodes;

namespace Orvano.Modules.Ai.Mcp;

/// <summary>
/// The agent token the <c>/mcp</c> gate checked for this request (spec 0035): the answer of its in process
/// <c>GET /v1/agent_token</c>. Scoped to the request; the tool handlers read it.
/// </summary>
internal sealed class McpCallerState
{
    /// <summary>The token's scopes, empty until the gate has checked it.</summary>
    public IReadOnlyList<string> Scopes { get; private set; } = [];

    /// <summary>The token's project ID (spec 0069), null until the gate has checked it.</summary>
    public string? ProjectId { get; private set; }

    /// <summary>Whether the gate checked a live token for this request.</summary>
    public bool Checked { get; private set; }

    public void Set(JsonObject token)
    {
        ArgumentNullException.ThrowIfNull(token);
        Scopes = [.. (token["scopes"] as JsonArray ?? []).OfType<JsonValue>().Select(v => v.TryGetValue(out string? s) ? s : null).OfType<string>()];
        ProjectId = token["project_id"] is JsonValue project && project.TryGetValue(out string? id) ? id : null;
        Checked = true;
    }
}
