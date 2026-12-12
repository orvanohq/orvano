using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.AgentTokens;

/// <summary>Whether a token may be used now. Worked out from two columns and the clock, never stored.</summary>
internal enum AgentTokenStatus
{
    Live,
    Expired,
    Revoked,
}

internal static class AgentTokenStatuses
{
    public const string LiveName = "live";
    public const string ExpiredName = "expired";
    public const string RevokedName = "revoked";

    public static string ToName(this AgentTokenStatus status) => status switch
    {
        AgentTokenStatus.Live => LiveName,
        AgentTokenStatus.Expired => ExpiredName,
        AgentTokenStatus.Revoked => RevokedName,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown agent token status."),
    };

    /// <summary><c>revoked</c> when revoked, else <c>expired</c> when <paramref name="expiresAt"/> is not later than now, else <c>live</c>.</summary>
    public static AgentTokenStatus Of(DateTimeOffset? revokedAt, DateTimeOffset expiresAt, DateTimeOffset now) =>
        revokedAt is not null ? AgentTokenStatus.Revoked
        : expiresAt <= now ? AgentTokenStatus.Expired
        : AgentTokenStatus.Live;
}

/// <summary>Why a token was revoked: the values of <c>revoked_reason</c> (spec 0033, "Data model").</summary>
internal static class AgentTokenRevokeReasons
{
    public const string Person = "person";
    public const string Agent = "agent";
    public const string IssuerSignedOut = "issuer_signed_out";
    public const string IssuerPasswordChanged = "issuer_password_changed";
    public const string IssuerPasswordReset = "issuer_password_reset";
    public const string IssuerDeleted = "issuer_deleted";
    public const string IssuerRemoved = "issuer_removed";

    /// <summary>The OAuth code the token came from was exchanged a second time (spec 0063, AC-16).</summary>
    public const string OAuthCodeReused = "oauth_code_reused";

    public static IReadOnlyList<string> All { get; } =
        [Person, Agent, IssuerSignedOut, IssuerPasswordChanged, IssuerPasswordReset, IssuerDeleted, IssuerRemoved, OAuthCodeReused];
}

/// <summary>A field the issue refused, with its code and reason.</summary>
internal sealed record AgentTokenFieldError(string Field, string Code, string Reason);

/// <summary>
/// An agent token (spec 0033): bound to one project, limited to an explicit list of scopes, capped by its issuer's live
/// role, and stored as the hash of its text. Nothing about it changes but its revoke, which is final; its expiry never
/// moves. Issued only through <see cref="Issue"/>, the one issuing rule later features (74) reuse.
/// </summary>
internal sealed class AgentToken
{
    /// <summary>The longest a name may be, in characters after trimming (the <c>DisplayName</c> rule of spec 0012).</summary>
    public const int MaxNameLength = 63;

    /// <summary>The shortest life a token may be issued with, in seconds.</summary>
    public const int MinLifetimeSeconds = 300;

    private AgentToken(
        AgentTokenId id, ProjectId projectId, OrganizationId organizationId, string name, byte[] secretHash, string secretHint, string[] scopes,
        bool dryRunOnly, AccountId issuedBy, DateTimeOffset expiresAt, DateTimeOffset createdAt, OAuthClientId? oAuthClientId, DateTimeOffset authorizedAt)
    {
        OAuthClientId = oAuthClientId;
        AuthorizedAt = authorizedAt;
        Id = id;
        ProjectId = projectId;
        OrganizationId = organizationId;
        Name = name;
        SecretHash = secretHash;
        SecretHint = secretHint;
        Scopes = scopes;
        DryRunOnly = dryRunOnly;
        IssuedBy = issuedBy;
        ExpiresAt = expiresAt;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public AgentTokenId Id { get; private set; }

    public ProjectId ProjectId { get; private set; }

    public OrganizationId OrganizationId { get; private set; }

    public string Name { get; private set; }

    public byte[] SecretHash { get; private set; }

    public string SecretHint { get; private set; }

    public string[] Scopes { get; private set; }

    public bool DryRunOnly { get; private set; }

    public AccountId IssuedBy { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    public DateTimeOffset? RevokedAt { get; private set; }

    public string? RevokedReason { get; private set; }

    /// <summary>Written only by the touch in <c>Identify</c>, never by the aggregate.</summary>
    public DateTimeOffset? LastUsedAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>The OAuth client it was issued to through a sign in (spec 0063), or <see langword="null"/> for one issued by hand.</summary>
    public OAuthClientId? OAuthClientId { get; private set; }

    /// <summary>
    /// When its issuer allowed it (spec 0063, AC-18): <see cref="CreatedAt"/> for a token issued by hand, the approval
    /// time for one issued through OAuth. The issuer ending job compares this, never <see cref="CreatedAt"/>.
    /// </summary>
    public DateTimeOffset AuthorizedAt { get; private set; }

    public AgentTokenStatus StatusAt(DateTimeOffset now) => AgentTokenStatuses.Of(RevokedAt, ExpiresAt, now);

    /// <summary>Whether a name passes the name rule: 1 to 63 characters after trimming, no control characters.</summary>
    public static bool IsValidName(string? name)
    {
        var trimmed = name?.Trim() ?? "";
        var length = trimmed.EnumerateRunes().Count();
        return length is > 0 and <= MaxNameLength && !trimmed.Any(char.IsControl);
    }

    /// <summary>
    /// A new token, or the reasons it cannot be issued (AC-3): the name rule; 1 to 17 scopes, each from
    /// <see cref="AgentScopes.All"/>, repeats dropped and stored in list order; a lifetime from 300 seconds to
    /// <paramref name="maxLifetime"/>, or <paramref name="defaultLifetime"/> when none is given. An OAuth exchange
    /// (spec 0063) passes the client and the approval time; a token issued by hand is authorized when it is made.
    /// </summary>
    public static (AgentToken? Token, IReadOnlyList<AgentTokenFieldError> Errors) Issue(
        ProjectId projectId, OrganizationId organizationId, string? name, IReadOnlyList<string?>? scopes, long? expiresInSeconds, bool dryRunOnly,
        AccountId issuedBy, AgentTokenSecret secret, TimeSpan defaultLifetime, TimeSpan maxLifetime, DateTimeOffset now,
        OAuthClientId? oauthClientId = null, DateTimeOffset? authorizedAt = null)
    {
        if (authorizedAt > now)
        {
            throw new ArgumentOutOfRangeException(nameof(authorizedAt), authorizedAt, "A token cannot be authorized after it is issued.");
        }

        ArgumentNullException.ThrowIfNull(secret);
        var errors = new List<AgentTokenFieldError>();
        var trimmed = name?.Trim() ?? "";
        var length = trimmed.EnumerateRunes().Count();
        if (length == 0)
        {
            errors.Add(new AgentTokenFieldError("name", "too_short", "An agent token name cannot be empty."));
        }
        else if (length > MaxNameLength)
        {
            errors.Add(new AgentTokenFieldError("name", "too_long", $"An agent token name is at most {MaxNameLength} characters."));
        }
        else if (trimmed.Any(char.IsControl))
        {
            errors.Add(new AgentTokenFieldError("name", "invalid_format", "An agent token name cannot hold control characters."));
        }

        var ordered = Array.Empty<string>();
        if (scopes is null || scopes.Count == 0)
        {
            errors.Add(new AgentTokenFieldError("scopes", "too_short", "An agent token needs at least one scope."));
        }
        else if (scopes.Count > AgentScopes.All.Count)
        {
            errors.Add(new AgentTokenFieldError("scopes", "too_long", $"An agent token holds at most {AgentScopes.All.Count} scopes."));
        }
        else if (scopes.Where(s => !AgentScopes.IsKnown(s)).Select(s => s ?? "null").Distinct(StringComparer.Ordinal).ToList() is { Count: > 0 } unknown)
        {
            errors.Add(new AgentTokenFieldError("scopes", "invalid",
                $"Not an agent scope: {string.Join(", ", unknown)}. A scope is one of {string.Join(", ", AgentScopes.All)}."));
        }
        else
        {
            ordered = [.. AgentScopes.All.Where(s => scopes.Contains(s, StringComparer.Ordinal))];
        }

        var lifetime = defaultLifetime;
        if (expiresInSeconds is { } seconds)
        {
            var max = (long)maxLifetime.TotalSeconds;
            if (seconds < MinLifetimeSeconds || seconds > max)
            {
                errors.Add(new AgentTokenFieldError("expires_in_seconds", "out_of_range",
                    $"An agent token lives from {MinLifetimeSeconds} seconds (5 minutes) to {max} seconds. Leave it out for {(long)defaultLifetime.TotalSeconds} seconds."));
            }
            else
            {
                lifetime = TimeSpan.FromSeconds(seconds);
            }
        }

        return errors.Count > 0
            ? (null, errors)
            : (new AgentToken(AgentTokenId.New(), projectId, organizationId, trimmed, secret.Hash, secret.Hint, ordered, dryRunOnly, issuedBy, now + lifetime, now,
                oauthClientId, authorizedAt ?? now), []);
    }

    /// <summary>Revokes the token for <paramref name="reason"/>. Answers <see langword="false"/> when it was revoked already.</summary>
    public bool Revoke(string reason, DateTimeOffset now)
    {
        if (!AgentTokenRevokeReasons.All.Contains(reason, StringComparer.Ordinal))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unknown revoke reason.");
        }

        if (RevokedAt is not null)
        {
            return false;
        }

        RevokedAt = now;
        RevokedReason = reason;
        UpdatedAt = now;
        return true;
    }
}
