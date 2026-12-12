using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The agent token events of spec 0033 ("Events"). No payload ever holds a token or its hash.

/// <summary>The payload of the <c>agent_token.created</c> event.</summary>
/// <param name="AgentTokenId">The new token.</param>
/// <param name="ProjectId">The project it is bound to.</param>
/// <param name="Name">The agent's name.</param>
/// <param name="Scopes">Its scopes, in <c>AgentScopes.All</c> order.</param>
/// <param name="DryRunOnly">Whether it may only dry run its changes.</param>
/// <param name="ExpiresAt">When it expires.</param>
/// <param name="IssuedBy">The account that issued it: for an OAuth sign in, the person who approved it (spec 0063).</param>
/// <param name="OAuthClientId">The OAuth client it was issued to through a sign in (spec 0063), or <see langword="null"/> for a token a person issued by hand.</param>
public sealed record AgentTokenCreated(
    AgentTokenId AgentTokenId, ProjectId ProjectId, string Name, IReadOnlyList<string> Scopes, bool DryRunOnly, DateTimeOffset ExpiresAt, AccountId IssuedBy,
    [property: System.Text.Json.Serialization.JsonPropertyName("oauth_client_id")] OAuthClientId? OAuthClientId = null)
{
    /// <summary>The event type and audit action: <c>agent_token.created</c>.</summary>
    public const string EventType = "agent_token.created";

    /// <summary>The event's definition, registered by the Ai module.</summary>
    public static EventDefinition<AgentTokenCreated> Definition { get; } = new(
        EventType,
        "An agent token was issued",
        "Sent when a developer or admin issues an agent token for a project, or when an MCP client exchanges the code a developer or admin approved for one. It never carries the token.",
        OrvanoJsonContext.Default.AgentTokenCreated);
}

/// <summary>The payload of the <c>agent_token.revoked</c> event.</summary>
/// <param name="AgentTokenId">The token.</param>
/// <param name="ProjectId">The project it is bound to.</param>
/// <param name="Name">The agent's name.</param>
/// <param name="Reason">
/// Why it ended: <c>person</c>, <c>agent</c>, <c>issuer_signed_out</c>, <c>issuer_password_changed</c>,
/// <c>issuer_password_reset</c>, <c>issuer_deleted</c>, <c>issuer_removed</c> or <c>oauth_code_reused</c> (spec 0063).
/// </param>
public sealed record AgentTokenRevoked(AgentTokenId AgentTokenId, ProjectId ProjectId, string Name, string Reason)
{
    /// <summary>The event type and audit action: <c>agent_token.revoked</c>.</summary>
    public const string EventType = "agent_token.revoked";

    /// <summary>The event's definition, registered by the Ai module.</summary>
    public static EventDefinition<AgentTokenRevoked> Definition { get; } = new(
        EventType,
        "An agent token was revoked",
        "Sent when a person or the agent itself revokes an agent token, or when its issuer signs out everywhere, changes or resets their password, is deleted or leaves the organization, or when the sign in code it came from is used a second time. The very next request with it is refused.",
        OrvanoJsonContext.Default.AgentTokenRevoked);
}
