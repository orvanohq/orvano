using Orvano.Contracts;
using Orvano.Infrastructure.Permissions;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Realtime.Connections;

/// <summary>
/// Who a connection acts as (spec 0042, "Data model"). Immutable: a label change, a renew or a moved expiry makes a new
/// one, swapped in under the connection's lock. The credential text is kept for rechecks and never logged.
/// </summary>
internal sealed record ConnectionCaller(
    ActorType ActorType,
    Guid? ActorId,
    UserId? UserId,
    UserSessionId? SessionId,
    SigningKeyId? SigningKeyId,
    IReadOnlyList<string> Scopes,
    IReadOnlyList<string> Labels,
    DateTimeOffset? ExpiresAt,
    string? Credential)
{
    private PermissionCaller? _permission;

    public static ConnectionCaller Guest { get; } = new(ActorType.Anonymous, null, null, null, null, [], [], null, null);

    public static ConnectionCaller From(CheckedCredential checkedCredential, string credential)
    {
        ArgumentNullException.ThrowIfNull(checkedCredential);
        return new ConnectionCaller(checkedCredential.Actor.Type, checkedCredential.Actor.Id, checkedCredential.UserId, checkedCredential.SessionId,
            checkedCredential.SigningKeyId, checkedCredential.Scopes, checkedCredential.Labels, checkedCredential.ExpiresAt, credential);
    }

    public bool IsGuest => ActorType == ActorType.Anonymous;

    /// <summary>The protocol's name for the caller: <c>user</c>, <c>guest</c>, <c>api_key</c>, <c>agent</c> or <c>function</c> (spec 0062).</summary>
    public string KindName => ActorType switch
    {
        ActorType.User => "user",
        ActorType.ApiKey => "api_key",
        ActorType.Agent => "agent",
        ActorType.Function => "function",
        _ => "guest",
    };

    /// <summary>The key the per credential cap counts on: the user, the key or the agent token; none for a guest.</summary>
    public string? CredentialKey => IsGuest ? null : KindName + ":" + ActorId?.ToString("N");

    /// <summary>The caller as the permission engine sees it, from the one shared bypass decision.</summary>
    public PermissionCaller Permission => _permission ??= IsGuest
        ? PermissionCaller.Guest
        : PermissionCaller.For(ActorType, UserId?.Value, Labels, Scopes);

    /// <summary>Whether a key or agent token holds <paramref name="scope"/>; a user or guest needs none.</summary>
    public bool HasScope(string scope) => ActorType is not (ActorType.ApiKey or ActorType.Agent or ActorType.Function) || Scopes.Contains(scope, StringComparer.Ordinal);

    /// <summary>Whether <paramref name="other"/> is the same caller (AC-12): the same user, key or agent token, or both guests.</summary>
    public bool SameCallerAs(ConnectionCaller other) =>
        other is not null && other.ActorType == ActorType && other.ActorId == ActorId;

    public ConnectionCaller WithLabels(IReadOnlyList<string> labels) => this with { Labels = labels, _permission = null };

    public ConnectionCaller WithExpiry(DateTimeOffset? expiresAt) => this with { ExpiresAt = expiresAt };

    public override string ToString() => $"{KindName} caller";
}
