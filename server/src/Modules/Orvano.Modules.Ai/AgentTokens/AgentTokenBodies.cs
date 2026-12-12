using System.ComponentModel.DataAnnotations;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.AgentTokens;

/// <summary>An agent token to issue in the project in <c>Orvano-Project</c>.</summary>
internal sealed class CreateAgentTokenRequest
{
    /// <summary>The agent's name, such as <c>Claude Code</c>: 1 to 63 characters after trimming, no control characters. Need not be unique.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Name { get; init; }

    /// <summary>
    /// 1 to 17 scopes: any of the sixteen API scopes but <c>auth.forward_client_ip</c>, and <c>admin</c>, which lets the
    /// agent's database calls skip every table permission rule. Repeats are dropped; the token stores them in list order.
    /// Never changes.
    /// </summary>
    [Required]
    [AgentScopeList]
    public required IReadOnlyList<string> Scopes { get; init; }

    /// <summary>
    /// How long the token works, in seconds: 300 (5 minutes) to 2592000 (30 days, unless the instance allows less or
    /// more). Left out, 28800 (8 hours, unless the instance changed it). There is no token that never expires.
    /// </summary>
    public long? ExpiresInSeconds { get; init; }

    /// <summary>When <see langword="true"/>, every change the agent sends must be a dry run (<c>Orvano-Dry-Run: true</c>); only revoking itself is real. Default <see langword="false"/>.</summary>
    public bool? DryRunOnly { get; init; }
}

/// <summary>A person, by ID and current name.</summary>
/// <param name="Id">The account; starts with <c>acc_</c>.</param>
/// <param name="Name">Its current name, or <see langword="null"/> when the account no longer exists.</param>
internal sealed record AgentTokenIssuerBody(AccountId Id, string? Name);

/// <summary>A project, by ID and name.</summary>
/// <param name="Id">The project; starts with <c>prj_</c>.</param>
/// <param name="Name">Its name.</param>
internal sealed record AgentTokenProjectBody(ProjectId Id, string Name);

/// <summary>The MCP client an agent token was issued to through an OAuth sign in (spec 0063).</summary>
/// <param name="Id">The client's row ID; starts with <c>oac_</c>.</param>
/// <param name="ClientId">Its OAuth <c>client_id</c>, or <see langword="null"/> when the client's row was trimmed.</param>
/// <param name="Name">The name the client gave itself, or <see langword="null"/> when the client's row was trimmed.</param>
internal sealed record AgentTokenOAuthClientBody(OAuthClientId Id, string? ClientId, string? Name)
{
    public static AgentTokenOAuthClientBody? Of(AgentToken token, IReadOnlyDictionary<OAuthClientId, OAuth.OAuthClient> clients) =>
        token.OAuthClientId is not { } id ? null
        : clients.TryGetValue(id, out var client) ? new AgentTokenOAuthClientBody(id, client.ClientId, client.Name)
        : new AgentTokenOAuthClientBody(id, null, null);

    /// <summary>The clients of a page of tokens, in one query.</summary>
    public static async Task<IReadOnlyDictionary<OAuthClientId, OAuth.OAuthClient>> ClientsAsync(
        Npgsql.NpgsqlDataSource database, IEnumerable<AgentToken> tokens, CancellationToken cancellationToken)
    {
        var ids = tokens.Select(t => t.OAuthClientId).OfType<OAuthClientId>().Distinct().ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<OAuthClientId, OAuth.OAuthClient>();
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await OAuth.OAuthClients.GetManyAsync(connection, null, ids, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>An agent token. Never the token itself or its hash.</summary>
/// <param name="Id">The token; starts with <c>agt_</c>.</param>
/// <param name="ProjectId">The one project it works in.</param>
/// <param name="Name">The agent's name.</param>
/// <param name="Scopes">The scopes it holds, in list order; <c>admin</c> last.</param>
/// <param name="DryRunOnly">Whether every change it sends must be a dry run.</param>
/// <param name="SecretHint">The token's last four characters; the console shows <c>ora_…hint</c>.</param>
/// <param name="Status"><c>live</c>, <c>expired</c> or <c>revoked</c>, worked out when the answer was made.</param>
/// <param name="IssuedBy">The person who issued it, whose current role caps what it may do.</param>
/// <param name="ExpiresAt">When it stops working.</param>
/// <param name="RevokedAt">When it was revoked, or <see langword="null"/>.</param>
/// <param name="RevokedReason">
/// Why it was revoked, or <see langword="null"/>: <c>person</c>, <c>agent</c>, <c>issuer_signed_out</c>,
/// <c>issuer_password_changed</c>, <c>issuer_password_reset</c>, <c>issuer_deleted</c>, <c>issuer_removed</c> or
/// <c>oauth_code_reused</c> (its OAuth code was used a second time).
/// </param>
/// <param name="LastUsedAt">When a call last used it, updated at most every few minutes; <see langword="null"/> for never.</param>
/// <param name="CreatedAt">When it was issued.</param>
/// <param name="UpdatedAt">When it last changed; a call that uses it does not change this.</param>
/// <param name="OAuthClient">The MCP client it was issued to through an OAuth sign in, or <see langword="null"/> for a token a person issued by hand.</param>
internal sealed record AgentTokenBody(
    AgentTokenId Id,
    ProjectId ProjectId,
    string Name,
    IReadOnlyList<string> Scopes,
    bool DryRunOnly,
    string SecretHint,
    string Status,
    AgentTokenIssuerBody IssuedBy,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt,
    string? RevokedReason,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    [property: System.Text.Json.Serialization.JsonPropertyName("oauth_client")] AgentTokenOAuthClientBody? OAuthClient)
{
    public static AgentTokenBody From(AgentToken token, string? issuerName, IReadOnlyDictionary<OAuthClientId, OAuth.OAuthClient> clients, DateTimeOffset now) =>
        new(token.Id, token.ProjectId, token.Name, token.Scopes, token.DryRunOnly, token.SecretHint, token.StatusAt(now).ToName(),
            new AgentTokenIssuerBody(token.IssuedBy, issuerName), token.ExpiresAt, token.RevokedAt, token.RevokedReason, token.LastUsedAt,
            token.CreatedAt, token.UpdatedAt, AgentTokenOAuthClientBody.Of(token, clients));

    /// <summary>The issuers' current names for a page of tokens, in one directory call.</summary>
    public static async Task<IReadOnlyDictionary<AccountId, AccountSummary>> IssuersAsync(
        IAccountDirectory accounts, IEnumerable<AgentToken> tokens, CancellationToken cancellationToken)
    {
        var ids = tokens.Select(t => t.IssuedBy).Distinct().ToList();
        return ids.Count == 0 ? new Dictionary<AccountId, AccountSummary>() : await accounts.GetManyAsync(ids, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>A new agent token with the token itself: shown in this answer only, never again.</summary>
/// <param name="Id">The token; starts with <c>agt_</c>.</param>
/// <param name="ProjectId">The one project it works in.</param>
/// <param name="Name">The agent's name.</param>
/// <param name="Scopes">The scopes it holds, in list order.</param>
/// <param name="DryRunOnly">Whether every change it sends must be a dry run.</param>
/// <param name="SecretHint">The token's last four characters.</param>
/// <param name="Status">Always <c>live</c> for a new token.</param>
/// <param name="IssuedBy">The person who issued it: the caller.</param>
/// <param name="ExpiresAt">When it stops working.</param>
/// <param name="RevokedAt">Always <see langword="null"/> for a new token.</param>
/// <param name="RevokedReason">Always <see langword="null"/> for a new token.</param>
/// <param name="LastUsedAt">Always <see langword="null"/> for a new token.</param>
/// <param name="CreatedAt">When it was issued.</param>
/// <param name="UpdatedAt">When it last changed.</param>
/// <param name="OAuthClient">Always <see langword="null"/>: a person issued it by hand.</param>
/// <param name="Token">The token, <c>ora_</c> and 48 characters, to send as <c>Authorization: Bearer &lt;token&gt;</c>. Store it now: it cannot be shown again. <see langword="null"/> in a dry run.</param>
internal sealed record NewAgentTokenBody(
    AgentTokenId Id,
    ProjectId ProjectId,
    string Name,
    IReadOnlyList<string> Scopes,
    bool DryRunOnly,
    string SecretHint,
    string Status,
    AgentTokenIssuerBody IssuedBy,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt,
    string? RevokedReason,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    [property: System.Text.Json.Serialization.JsonPropertyName("oauth_client")] AgentTokenOAuthClientBody? OAuthClient,
    string? Token)
{
    public static NewAgentTokenBody From(AgentToken token, AgentTokenSecret secret, string? issuerName, bool dryRun, DateTimeOffset now) =>
        new(token.Id, token.ProjectId, token.Name, token.Scopes, token.DryRunOnly, token.SecretHint, token.StatusAt(now).ToName(),
            new AgentTokenIssuerBody(token.IssuedBy, issuerName), token.ExpiresAt, token.RevokedAt, token.RevokedReason, token.LastUsedAt,
            token.CreatedAt, token.UpdatedAt, null, dryRun ? null : secret.Reveal());
}

/// <summary>The calling agent token itself, with its project.</summary>
/// <param name="Id">The token; starts with <c>agt_</c>.</param>
/// <param name="ProjectId">The one project it works in.</param>
/// <param name="Name">The agent's name.</param>
/// <param name="Scopes">The scopes it holds, in list order.</param>
/// <param name="DryRunOnly">Whether every change it sends must be a dry run.</param>
/// <param name="SecretHint">The token's last four characters.</param>
/// <param name="Status">Always <c>live</c>: only a live token gets this answer.</param>
/// <param name="IssuedBy">The person who issued it, whose current role caps what it may do.</param>
/// <param name="ExpiresAt">When it stops working.</param>
/// <param name="RevokedAt">Always <see langword="null"/>.</param>
/// <param name="RevokedReason">Always <see langword="null"/>.</param>
/// <param name="LastUsedAt">When a call last used it, updated at most every few minutes.</param>
/// <param name="CreatedAt">When it was issued.</param>
/// <param name="UpdatedAt">When it last changed.</param>
/// <param name="OAuthClient">The MCP client it was issued to through an OAuth sign in, or <see langword="null"/> for a token a person issued by hand.</param>
/// <param name="Project">The project it works in, by ID and name.</param>
internal sealed record CurrentAgentTokenBody(
    AgentTokenId Id,
    ProjectId ProjectId,
    string Name,
    IReadOnlyList<string> Scopes,
    bool DryRunOnly,
    string SecretHint,
    string Status,
    AgentTokenIssuerBody IssuedBy,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt,
    string? RevokedReason,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    [property: System.Text.Json.Serialization.JsonPropertyName("oauth_client")] AgentTokenOAuthClientBody? OAuthClient,
    AgentTokenProjectBody Project)
{
    public static CurrentAgentTokenBody From(AgentToken token, string? issuerName, IReadOnlyDictionary<OAuthClientId, OAuth.OAuthClient> clients,
        AgentTokenProjectBody project, DateTimeOffset now) =>
        new(token.Id, token.ProjectId, token.Name, token.Scopes, token.DryRunOnly, token.SecretHint, token.StatusAt(now).ToName(),
            new AgentTokenIssuerBody(token.IssuedBy, issuerName), token.ExpiresAt, token.RevokedAt, token.RevokedReason, token.LastUsedAt,
            token.CreatedAt, token.UpdatedAt, AgentTokenOAuthClientBody.Of(token, clients), project);
}
