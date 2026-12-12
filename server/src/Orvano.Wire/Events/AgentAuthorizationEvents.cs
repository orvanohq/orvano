using System.Text.Json.Serialization;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The OAuth sign in events of spec 0063 ("Events"). No payload holds a handle, a code, a verifier, a challenge, the
// state or a token.

/// <summary>The payload of the <c>agent_authorization.approved</c> event.</summary>
/// <param name="OAuthClientId">The MCP client the person approved.</param>
/// <param name="ClientName">The client's name as shown on the consent page.</param>
/// <param name="RedirectUri">Where the code went.</param>
/// <param name="ProjectId">The project the token will be bound to.</param>
/// <param name="Name">The agent name the person chose.</param>
/// <param name="Scopes">The scopes the person granted, in <c>AgentScopes.All</c> order.</param>
/// <param name="DryRunOnly">Whether the token may only dry run its changes.</param>
/// <param name="ExpiresInSeconds">The token's lifetime, counted from the exchange.</param>
public sealed record AgentAuthorizationApproved(
    [property: JsonPropertyName("oauth_client_id")] OAuthClientId OAuthClientId, string ClientName, string RedirectUri, ProjectId ProjectId, string Name,
    IReadOnlyList<string> Scopes, bool DryRunOnly, long ExpiresInSeconds)
{
    /// <summary>The event type and audit action: <c>agent_authorization.approved</c>.</summary>
    public const string EventType = "agent_authorization.approved";

    /// <summary>The event's definition, registered by the Ai module.</summary>
    public static EventDefinition<AgentAuthorizationApproved> Definition { get; } = new(
        EventType,
        "A person let an MCP client sign in",
        "Sent when a developer or admin approves an MCP client's OAuth sign in for a project. The client gets its agent token when it exchanges the one minute code; that writes agent_token.created.",
        OrvanoJsonContext.Default.AgentAuthorizationApproved);
}

/// <summary>The payload of the <c>agent_authorization.denied</c> event.</summary>
/// <param name="OAuthClientId">The MCP client the person denied.</param>
/// <param name="ClientName">The client's name as shown on the consent page.</param>
/// <param name="RedirectUri">Where the denial went.</param>
public sealed record AgentAuthorizationDenied(
    [property: JsonPropertyName("oauth_client_id")] OAuthClientId OAuthClientId, string ClientName, string RedirectUri)
{
    /// <summary>The event type and audit action: <c>agent_authorization.denied</c>.</summary>
    public const string EventType = "agent_authorization.denied";

    /// <summary>The event's definition, registered by the Ai module.</summary>
    public static EventDefinition<AgentAuthorizationDenied> Definition { get; } = new(
        EventType,
        "A person refused an MCP client's sign in",
        "Sent when a signed in person denies an MCP client's OAuth sign in. It names no project.",
        OrvanoJsonContext.Default.AgentAuthorizationDenied);
}
