using System.ComponentModel.DataAnnotations;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.ApiKeys;

/// <summary>A server key to create in the project in <c>Orvano-Project</c>.</summary>
internal sealed class CreateApiKeyRequest
{
    /// <summary>A name for people: 1 to 63 characters after trimming, no control characters. Need not be unique.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Name { get; init; }

    /// <summary>1 to 16 scopes from the scope list. Repeats are dropped; the key stores them in list order. Never changes.</summary>
    [Required]
    [ScopeList]
    public required IReadOnlyList<string> Scopes { get; init; }

    /// <summary>When the key stops working: later than now and at most 10 years ahead. Leave it out or send <c>null</c> for no expiry.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
}

/// <summary>A new name for a key. The name is the only thing about a key that can change.</summary>
internal sealed class UpdateApiKeyRequest
{
    /// <summary>A new name: 1 to 63 characters after trimming, no control characters.</summary>
    public Optional<string?> Name { get; init; }
}

/// <summary>How to roll a key.</summary>
internal sealed class RollApiKeyRequest
{
    /// <summary>
    /// How long the old key keeps working, in seconds: 0 to 604800 (7 days). Left out, the instance default
    /// (<c>Projects:ApiKeys:DefaultRollGrace</c>, 24 hours unless changed). <c>0</c> ends the old key at once.
    /// </summary>
    [Range(0, 604800)]
    public int? GracePeriodSeconds { get; init; }
}

/// <summary>A server key. Never its secret or the secret's hash.</summary>
/// <param name="Id">The key; starts with <c>key_</c>.</param>
/// <param name="ProjectId">The one project it works in.</param>
/// <param name="Name">Its name.</param>
/// <param name="Scopes">The scopes it holds, in list order.</param>
/// <param name="SecretHint">The secret's last four characters; the console shows <c>ork_…hint</c>.</param>
/// <param name="Status"><c>live</c>, <c>expired</c> or <c>revoked</c>, worked out when the answer was made.</param>
/// <param name="ExpiresAt">When it stops working, or <see langword="null"/> for never.</param>
/// <param name="RevokedAt">When it was revoked, or <see langword="null"/>.</param>
/// <param name="LastUsedAt">When a call last used it, updated at most every few minutes; <see langword="null"/> for never.</param>
/// <param name="RolledToId">The key that replaced it in a roll, or <see langword="null"/>.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When it last changed; a call that uses it does not change this.</param>
internal sealed record ApiKeyBody(
    ApiKeyId Id,
    ProjectId ProjectId,
    string Name,
    IReadOnlyList<string> Scopes,
    string SecretHint,
    string Status,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? LastUsedAt,
    ApiKeyId? RolledToId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static ApiKeyBody From(ApiKey key, DateTimeOffset now) =>
        new(key.Id, key.ProjectId, key.Name, key.Scopes, key.SecretHint, key.StatusAt(now).ToName(), key.ExpiresAt, key.RevokedAt,
            key.LastUsedAt, key.RolledToId, key.CreatedAt, key.UpdatedAt);
}

/// <summary>A new server key with its secret: shown in this answer only, never again.</summary>
/// <param name="Id">The key; starts with <c>key_</c>.</param>
/// <param name="ProjectId">The one project it works in.</param>
/// <param name="Name">Its name.</param>
/// <param name="Scopes">The scopes it holds, in list order.</param>
/// <param name="SecretHint">The secret's last four characters.</param>
/// <param name="Status">Always <c>live</c> for a new key.</param>
/// <param name="ExpiresAt">When it stops working, or <see langword="null"/> for never.</param>
/// <param name="RevokedAt">Always <see langword="null"/> for a new key.</param>
/// <param name="LastUsedAt">Always <see langword="null"/> for a new key.</param>
/// <param name="RolledToId">Always <see langword="null"/> for a new key.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When it last changed.</param>
/// <param name="Secret">The secret, <c>ork_</c> and 48 characters, to send as <c>Authorization: Bearer &lt;secret&gt;</c>. Store it now: it cannot be shown again. <see langword="null"/> in a dry run.</param>
internal sealed record NewApiKeyBody(
    ApiKeyId Id,
    ProjectId ProjectId,
    string Name,
    IReadOnlyList<string> Scopes,
    string SecretHint,
    string Status,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? LastUsedAt,
    ApiKeyId? RolledToId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Secret)
{
    public static NewApiKeyBody From(ApiKey key, ApiKeySecret secret, bool dryRun, DateTimeOffset now) =>
        new(key.Id, key.ProjectId, key.Name, key.Scopes, key.SecretHint, key.StatusAt(now).ToName(), key.ExpiresAt, key.RevokedAt,
            key.LastUsedAt, key.RolledToId, key.CreatedAt, key.UpdatedAt, dryRun ? null : secret.Reveal());
}
