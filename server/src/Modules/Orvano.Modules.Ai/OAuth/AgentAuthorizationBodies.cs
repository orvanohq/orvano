using System.ComponentModel.DataAnnotations;
using System.Net;
using Orvano.Infrastructure.Api.Access;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>The MCP client asking to sign in.</summary>
/// <param name="Id">The client's row ID; starts with <c>oac_</c>.</param>
/// <param name="ClientId">Its OAuth <c>client_id</c>: the <c>oac_</c> ID for a registered client, its metadata document URL (in ASCII) otherwise.</param>
/// <param name="Name">The name the client gives itself. Orvano verifies it only by the host of a metadata document URL.</param>
/// <param name="Kind"><c>registered</c> (dynamic registration) or <c>metadata_document</c> (a client ID metadata document).</param>
internal sealed record AgentAuthorizationClientBody(OAuthClientId Id, string ClientId, string Name, string Kind);

/// <summary>A sign in request waiting in this browser for a person's answer (spec 0063, AC-10). Never the handle.</summary>
/// <param name="Client">The client asking.</param>
/// <param name="ClientHost">The host of a metadata document client's URL, in ASCII (punycode for an international name); <see langword="null"/> for a registered client.</param>
/// <param name="ClientCreatedAt">When a registered client registered; <see langword="null"/> for a metadata document client.</param>
/// <param name="RedirectUri">Where the answer goes, exactly as the client sent it.</param>
/// <param name="RedirectOrigin">Where the answer goes, shown to the person: <c>scheme://host[:port]</c> in ASCII, or <c>scheme:</c> for an app's own scheme.</param>
/// <param name="RedirectLoopback">Whether the answer goes to an app on the person's own computer (<c>http</c> on a loopback host).</param>
/// <param name="RequestedScopes">The known scopes the client asked for, in list order. Unknown ones are dropped.</param>
/// <param name="SuggestedName">A name for the agent token: the client's name cut to 63 characters, or <c>MCP client</c>.</param>
/// <param name="Resource">The MCP endpoint the token is for.</param>
/// <param name="ClientIp">The address that started the sign in, or <see langword="null"/>.</param>
/// <param name="ApproverIp">The caller's own address, or <see langword="null"/>.</param>
/// <param name="CreatedAt">When the sign in started.</param>
/// <param name="ExpiresAt">Until when it can be answered.</param>
/// <param name="Status">Always <c>pending</c>: only a waiting request gets this answer.</param>
/// <param name="RequestTag">Names this request without revealing it. Send it back as <c>request_tag</c> when you approve: Orvano refuses the approve when the request waiting in this browser is no longer this one.</param>
internal sealed record AgentAuthorizationRequestBody(
    AgentAuthorizationClientBody Client,
    string? ClientHost,
    DateTimeOffset? ClientCreatedAt,
    string RedirectUri,
    string RedirectOrigin,
    bool RedirectLoopback,
    IReadOnlyList<string> RequestedScopes,
    string SuggestedName,
    string Resource,
    string? ClientIp,
    string? ApproverIp,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    string Status,
    string RequestTag)
{
    public static string? Ip(IPAddress? address) => address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4().ToString() : address?.ToString();
}

/// <summary>What the person allows the MCP client: the agent token it gets in the project in <c>Orvano-Project</c>.</summary>
internal sealed class ApproveAgentAuthorizationRequest
{
    /// <summary>The <c>request_tag</c> from <c>agent_authorization.get</c>: the request this approve is for.</summary>
    [Required]
    [StringLength(64)]
    public required string RequestTag { get; init; }

    /// <summary>The agent's name: 1 to 63 characters after trimming, no control characters.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Name { get; init; }

    /// <summary>1 to 18 scopes, as for an agent token: any API scope but <c>auth.forward_client_ip</c>, and <c>admin</c>. Repeats are dropped.</summary>
    [Required]
    [AgentScopeList]
    public required IReadOnlyList<string> Scopes { get; init; }

    /// <summary>How long the token works once the client receives it, in seconds: 300 to 2592000 (unless the instance allows less or more). Left out, 28800 (8 hours).</summary>
    public long? ExpiresInSeconds { get; init; }

    /// <summary>When <see langword="true"/>, every change the agent sends must be a dry run. Default <see langword="false"/>.</summary>
    public bool? DryRunOnly { get; init; }
}

/// <summary>The person's answer, and where the browser goes next.</summary>
/// <param name="Status"><c>approved</c> or <c>denied</c>.</param>
/// <param name="RedirectTo">
/// The client's redirect URI with the answer: a one minute <c>code</c> when approved, <c>error=access_denied</c> when
/// denied, plus <c>state</c> and <c>iss</c>. Send the browser there. <see langword="null"/> in a dry run.
/// </param>
internal sealed record AgentAuthorizationDecisionBody(string Status, string? RedirectTo);
