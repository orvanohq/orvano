using Orvano.Wire.Ids;

namespace Orvano.Wire.Audit;

/// <summary>
/// One change an agent made in a project (spec 0080): an audit row whose actor is an agent token, as the console's AI
/// area shows it. It never carries the caller's IP address or the organization.
/// </summary>
/// <param name="Id">The audit event's ID, <c>aud_…</c>.</param>
/// <param name="OccurredAt">When the change happened, in UTC.</param>
/// <param name="Agent">The agent token that made the change.</param>
/// <param name="McpTool">
/// The MCP tool whose call made the change (<c>delete_bucket</c>), or <see langword="null"/> for a call straight to the API.
/// </param>
/// <param name="Action">What was done: the event type, such as <c>bucket.deleted</c>.</param>
/// <param name="Target">What the change was made to.</param>
/// <param name="Diff">
/// The changed fields before and after, or <see langword="null"/> when none were recorded. Always <see langword="null"/>
/// for a viewer: a diff can hold settings a viewer cannot read elsewhere.
/// </param>
/// <param name="RequestId">The request that made the change, <c>req_…</c>, or <see langword="null"/>.</param>
public sealed record AgentActivity(
    AuditEventId Id,
    DateTimeOffset OccurredAt,
    AgentActivityAgent Agent,
    string? McpTool,
    string Action,
    AuditTarget Target,
    AuditDiffBody? Diff,
    RequestId? RequestId);

/// <summary>The agent token behind one agent activity entry.</summary>
/// <param name="Id">The token's ID, <c>agt_…</c>.</param>
/// <param name="Name">The token's name when the change was made, or <see langword="null"/> when none was stored.</param>
public sealed record AgentActivityAgent(AgentTokenId Id, string? Name);

/// <summary>How an agent's change reached Orvano (spec 0080).</summary>
public static class AgentActivityVia
{
    /// <summary>Through a tool call on <c>/mcp</c>.</summary>
    public const string Mcp = "mcp";

    /// <summary>Straight to the API with the agent token.</summary>
    public const string Api = "api";

    /// <summary>Both values, in the order the contract lists them.</summary>
    public static IReadOnlyList<string> All { get; } = [Mcp, Api];
}
