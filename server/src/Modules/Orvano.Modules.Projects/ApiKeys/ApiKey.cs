using Orvano.Modules.Projects.Domain;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.ApiKeys;

/// <summary>Whether a key may be used now. Worked out from two columns and the clock, never stored.</summary>
internal enum ApiKeyStatus
{
    Live,
    Expired,
    Revoked,
}

internal static class ApiKeyStatuses
{
    public static string ToName(this ApiKeyStatus status) => status switch
    {
        ApiKeyStatus.Live => "live",
        ApiKeyStatus.Expired => "expired",
        ApiKeyStatus.Revoked => "revoked",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown key status."),
    };

    /// <summary><c>revoked</c> when revoked, else <c>expired</c> when <paramref name="expiresAt"/> is not later than now, else <c>live</c>.</summary>
    public static ApiKeyStatus Of(DateTimeOffset? revokedAt, DateTimeOffset? expiresAt, DateTimeOffset now) =>
        revokedAt is not null ? ApiKeyStatus.Revoked
        : expiresAt is { } expires && expires <= now ? ApiKeyStatus.Expired
        : ApiKeyStatus.Live;
}

/// <summary>A field the create refused, with its code and reason.</summary>
internal sealed record ApiKeyFieldError(string Field, string Code, string Reason);

/// <summary>
/// A server key (spec 0013): bound to one project, limited to an explicit list of scopes, stored as the hash of its
/// secret. Only its name can change; its scopes and hash never do, its expiry only moves earlier, and a revoke is final.
/// </summary>
internal sealed class ApiKey
{
    /// <summary>How many years ahead a key's expiry may be at most.</summary>
    public const int MaxLifetimeYears = 10;

    private ApiKey(ApiKeyId id, ProjectId projectId, string name, byte[] secretHash, string secretHint, string[] scopes, DateTimeOffset? expiresAt, DateTimeOffset createdAt)
    {
        Id = id;
        ProjectId = projectId;
        Name = name;
        SecretHash = secretHash;
        SecretHint = secretHint;
        Scopes = scopes;
        ExpiresAt = expiresAt;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public ApiKeyId Id { get; private set; }

    public ProjectId ProjectId { get; private set; }

    public string Name { get; private set; }

    public byte[] SecretHash { get; private set; }

    public string SecretHint { get; private set; }

    public string[] Scopes { get; private set; }

    public DateTimeOffset? ExpiresAt { get; private set; }

    public DateTimeOffset? RevokedAt { get; private set; }

    /// <summary>Written only by the touch in <c>Identify</c>, never by the aggregate.</summary>
    public DateTimeOffset? LastUsedAt { get; private set; }

    public ApiKeyId? RolledToId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public ApiKeyStatus StatusAt(DateTimeOffset now) => ApiKeyStatuses.Of(RevokedAt, ExpiresAt, now);

    /// <summary>
    /// A new key, or the reasons it cannot be made (AC-3): the name rule; 1 to 16 scopes, each from
    /// <see cref="ApiScopes.All"/>, repeats dropped and stored in list order, <c>auth.forward_client_ip</c> only alone
    /// (spec 0026); an expiry later than now and at most ten
    /// years ahead, or none.
    /// </summary>
    public static (ApiKey? Key, IReadOnlyList<ApiKeyFieldError> Errors) Create(
        ProjectId projectId, string? name, IReadOnlyList<string?>? scopes, DateTimeOffset? expiresAt, ApiKeySecret secret, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var errors = new List<ApiKeyFieldError>();
        if (!DisplayName.TryCheck(name, "key", out var trimmed, out var code, out var reason))
        {
            errors.Add(new ApiKeyFieldError("name", code, reason));
        }

        var ordered = Array.Empty<string>();
        if (scopes is null || scopes.Count == 0)
        {
            errors.Add(new ApiKeyFieldError("scopes", "too_short", "A key needs at least one scope."));
        }
        else if (scopes.Count > ApiScopes.All.Count)
        {
            errors.Add(new ApiKeyFieldError("scopes", "too_long", $"A key holds at most {ApiScopes.All.Count} scopes."));
        }
        else if (scopes.Where(s => !ApiScopes.IsKnown(s)).Select(s => s ?? "null").Distinct(StringComparer.Ordinal).ToList() is { Count: > 0 } unknown)
        {
            errors.Add(new ApiKeyFieldError("scopes", "invalid", $"Not a scope: {string.Join(", ", unknown)}. A scope is one of {string.Join(", ", ApiScopes.All)}."));
        }
        else
        {
            ordered = [.. ApiScopes.All.Where(s => scopes.Contains(s, StringComparer.Ordinal))];
            if (ordered.Length > 1 && ordered.Contains(ApiScopes.AuthForwardClientIp, StringComparer.Ordinal))
            {
                // Spec 0026, AC-15: a key either forwards the end user's address or does work, never both.
                errors.Add(new ApiKeyFieldError("scopes", "forward_scope_alone",
                    $"A key with {ApiScopes.AuthForwardClientIp} holds no other scope. Make a second key for the other scopes."));
                ordered = [];
            }
        }

        if (expiresAt is { } expires)
        {
            if (expires <= now)
            {
                errors.Add(new ApiKeyFieldError("expires_at", "invalid", "A key's expiry must be later than now. Leave it out for no expiry."));
            }
            else if (expires > now.AddYears(MaxLifetimeYears))
            {
                errors.Add(new ApiKeyFieldError("expires_at", "invalid", "A key's expiry is at most 10 years from now."));
            }
        }

        return errors.Count > 0
            ? (null, errors)
            : (new ApiKey(ApiKeyId.New(), projectId, trimmed, secret.Hash, secret.Hint, ordered, expiresAt, now), []);
    }

    /// <summary>
    /// The key that replaces this one in a roll: the same name and scopes, a new secret, and an expiry as long after
    /// now as this key's was after its creation (none when it had none).
    /// </summary>
    public ApiKey Successor(ApiKeySecret secret, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(secret);
        DateTimeOffset? expiresAt = ExpiresAt is { } expires ? now + (expires - CreatedAt) : null;
        return new ApiKey(ApiKeyId.New(), ProjectId, Name, secret.Hash, secret.Hint, [.. Scopes], expiresAt, now);
    }

    /// <summary>Ends this key's life at the earlier of its expiry and <paramref name="graceEnd"/>, naming its successor.</summary>
    public void RolledTo(ApiKeyId successor, DateTimeOffset graceEnd, DateTimeOffset now)
    {
        if (RolledToId is not null)
        {
            throw new InvalidOperationException("A key is rolled at most once.");
        }

        ExpiresAt = ExpiresAt is { } expires && expires < graceEnd ? expires : graceEnd;
        RolledToId = successor;
        UpdatedAt = now;
    }

    /// <summary>Gives the key a checked name. Answers whether it changed, compared exactly.</summary>
    public bool Rename(string name, DateTimeOffset now)
    {
        if (string.Equals(name, Name, StringComparison.Ordinal))
        {
            return false;
        }

        Name = name;
        UpdatedAt = now;
        return true;
    }

    /// <summary>Revokes the key. Answers <see langword="false"/> when it was revoked already.</summary>
    public bool Revoke(DateTimeOffset now)
    {
        if (RevokedAt is not null)
        {
            return false;
        }

        RevokedAt = now;
        UpdatedAt = now;
        return true;
    }
}
