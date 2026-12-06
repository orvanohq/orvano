using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.UserSessions.Tokens;

/// <summary>
/// Parsed public keys by <c>kid</c> (spec 0016, "Caches"). A key enters only after a database read found its row, so a
/// caller cannot grow the cache with made up IDs. An entry is dropped 5 minutes after its last use and when its project's
/// keys change in this process; a stale entry is harmless, because the row decides on every request whether a key may
/// still verify.
/// </summary>
internal sealed class PublicKeyCache(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private const int PruneAbove = 10_000;

    private readonly ConcurrentDictionary<SigningKeyId, Entry> _keys = new();

    public SecurityKey? Find(SigningKeyId kid)
    {
        if (!_keys.TryGetValue(kid, out var entry))
        {
            return null;
        }

        var now = time.GetUtcNow();
        if (now - entry.LastUsed > Lifetime)
        {
            _keys.TryRemove(kid, out _);
            return null;
        }

        _keys[kid] = entry with { LastUsed = now };
        return entry.Key;
    }

    /// <summary>Parses the stored JWK and keeps it. Answers <see langword="null"/> for a JWK that is not a P-256 public key.</summary>
    public SecurityKey? Add(SigningKeyId kid, ProjectId projectId, string publicJwk)
    {
        var key = Parse(publicJwk, kid);
        if (key is null)
        {
            return null;
        }

        if (_keys.Count > PruneAbove)
        {
            _keys.Clear();
        }

        _keys[kid] = new Entry(key, projectId, time.GetUtcNow());
        return key;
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

    internal static ECDsaSecurityKey? Parse(string publicJwk, SigningKeyId kid)
    {
        try
        {
            using var document = JsonDocument.Parse(publicJwk);
            var root = document.RootElement;
            if (root.GetProperty("kty").GetString() != "EC" || root.GetProperty("crv").GetString() != "P-256")
            {
                return null;
            }

            var parameters = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint
                {
                    X = Base64Url.DecodeFromChars(root.GetProperty("x").GetString()),
                    Y = Base64Url.DecodeFromChars(root.GetProperty("y").GetString()),
                },
            };
            return new ECDsaSecurityKey(ECDsa.Create(parameters)) { KeyId = kid.ToString() };
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or CryptographicException)
        {
            return null;
        }
    }

    private sealed record Entry(SecurityKey Key, ProjectId ProjectId, DateTimeOffset LastUsed);
}
