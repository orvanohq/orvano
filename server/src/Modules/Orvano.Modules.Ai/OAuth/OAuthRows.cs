using System.Net;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>The two kinds of OAuth client (spec 0063, "Data model").</summary>
internal static class OAuthClientKinds
{
    /// <summary>Registered through <c>POST /oauth/register</c>; its <c>client_id</c> is its <c>oac_</c> ID.</summary>
    public const string Registered = "registered";

    /// <summary>Known by a client metadata document URL (CIMD), which is its <c>client_id</c>.</summary>
    public const string MetadataDocument = "metadata_document";
}

/// <summary>The states of an <c>ai.oauth_requests</c> row.</summary>
internal static class OAuthRequestStatuses
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Denied = "denied";
}

/// <summary>
/// An <c>ai.oauth_clients</c> row (spec 0063): instance level, no project, so no wall. Mapped for the migration and
/// read through EF Core for the token bodies; the OAuth server writes it with plain SQL.
/// </summary>
internal sealed class OAuthClientRow
{
    public OAuthClientId Id { get; set; }

    public string Kind { get; set; } = "";

    public string ClientId { get; set; } = "";

    public string Name { get; set; } = "";

    public string[] RedirectUris { get; set; } = [];

    public IPAddress? CreatedIp { get; set; }

    public DateTimeOffset? MetadataFetchedAt { get; set; }

    public DateTimeOffset? LastUsedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>An <c>ai.oauth_requests</c> row (spec 0063, AC-9): one pending sign in, keyed by the SHA-256 of its handle. No project, no wall.</summary>
internal sealed class OAuthRequestRow
{
    public byte[] HandleHash { get; set; } = [];

    public OAuthClientId ClientId { get; set; }

    public string RedirectUri { get; set; } = "";

    public string CodeChallenge { get; set; } = "";

    public string? State { get; set; }

    public string[] RequestedScopes { get; set; } = [];

    public string Resource { get; set; } = "";

    public IPAddress? ClientIp { get; set; }

    public string? UserAgent { get; set; }

    public string Status { get; set; } = OAuthRequestStatuses.Pending;

    public AccountId? DecidedBy { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>An <c>ai.oauth_codes</c> row (spec 0063, AC-11): an approved, single use code, keyed by its SHA-256, behind the project wall.</summary>
internal sealed class OAuthCodeRow
{
    public byte[] CodeHash { get; set; } = [];

    public ProjectId ProjectId { get; set; }

    public OrganizationId OrganizationId { get; set; }

    public OAuthClientId ClientId { get; set; }

    public string RedirectUri { get; set; } = "";

    public string CodeChallenge { get; set; } = "";

    public string Resource { get; set; } = "";

    public string Name { get; set; } = "";

    public string[] Scopes { get; set; } = [];

    public int LifetimeSeconds { get; set; }

    public bool DryRunOnly { get; set; }

    public AccountId IssuedBy { get; set; }

    public DateTimeOffset DecidedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? UsedAt { get; set; }

    public AgentTokenId? AgentTokenId { get; set; }
}
