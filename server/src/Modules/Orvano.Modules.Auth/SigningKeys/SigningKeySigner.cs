using System.Collections.Concurrent;
using System.Security.Cryptography;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.SigningKeys;

/// <summary>
/// Opens a signing key's private half (spec 0016, "Caches"): unprotects it under the project's data key and keeps the
/// parsed key by <c>kid</c> for 5 minutes after its last use. The row the caller read in its transaction always decides
/// which key signs; the cache only saves the unprotect.
/// </summary>
internal sealed class SigningKeySigner(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<SigningKeyId, Entry> _keys = new();

    public async Task<ECDsa> OpenAsync(ISecretProtector protector, ProjectId projectId, CurrentSigningKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(key);
        var now = time.GetUtcNow();
        if (_keys.TryGetValue(key.Id, out var cached) && now - cached.LastUsed <= Lifetime)
        {
            _keys[key.Id] = cached with { LastUsed = now };
            return cached.Key;
        }

        var secret = await protector.UnprotectAsync(SecretScope.ForProject(projectId), SigningKeyJobs.Purpose, key.ProtectedPrivateKey, key.Id.ToString(), cancellationToken).ConfigureAwait(false);
        var pkcs8 = Convert.FromBase64String(secret.Reveal());
        try
        {
            var parsed = ECDsa.Create();
            parsed.ImportPkcs8PrivateKey(pkcs8, out _);
            _keys[key.Id] = new Entry(parsed, projectId, now);
            return parsed;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }
    }

    /// <summary>Drops every key of the project.</summary>
    public void Forget(ProjectId projectId)
    {
        foreach (var (kid, entry) in _keys)
        {
            if (entry.ProjectId == projectId)
            {
                _keys.TryRemove(kid, out _);
            }
        }
    }

    private sealed record Entry(ECDsa Key, ProjectId ProjectId, DateTimeOffset LastUsed);
}
