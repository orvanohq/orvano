using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Secrets;

/// <summary>
/// Unwrapped data keys in memory (spec 0009, "The data key cache"): one entry reachable by scope and by data key ID,
/// at most 1,000 entries, each dropped <c>Secrets:DataKeyCacheTtl</c> after it was added. A caller rents an entry and
/// returns it; an entry's bytes are zeroed only once it is evicted and no call still holds it. A deleted project's
/// tombstone keeps a load that raced the delete from bringing its key back for one TTL.
/// </summary>
internal sealed class DataKeyCache
{
    public const int MaxEntries = 1000;

    private readonly ConcurrentDictionary<SecretScope, Entry> _byScope = new();
    private readonly ConcurrentDictionary<Guid, Entry> _byId = new();
    private readonly Dictionary<ProjectId, DateTimeOffset> _tombstones = [];
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _ttl;

    public DataKeyCache(IOptions<SecretsOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        _time = time;
        _ttl = options.Value.DataKeyCacheTtl;
    }

    /// <summary>How many entries the cache holds.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _byScope.Count;
            }
        }
    }

    public bool TryRent(SecretScope scope, out Lease lease) => TryRent(_byScope.GetValueOrDefault(scope), out lease);

    public bool TryRent(Guid dataKeyId, out Lease lease) => TryRent(_byId.GetValueOrDefault(dataKeyId), out lease);

    /// <summary>
    /// Offers a key just read or made. The cache keeps its own pinned copy, so the caller still owns (and zeroes) its
    /// bytes. Refused with a TTL of zero, while the project's tombstone stands, or when the scope already has an entry.
    /// </summary>
    public bool Offer(SecretScope scope, Guid dataKeyId, ReadOnlySpan<byte> key)
    {
        if (_ttl <= TimeSpan.Zero)
        {
            return false;
        }

        var now = _time.GetUtcNow();
        lock (_gate)
        {
            Sweep(now);
            if (scope.ProjectId is { } project && _tombstones.TryGetValue(project, out var until) && until > now)
            {
                return false;
            }

            if (_byScope.ContainsKey(scope) || _byId.ContainsKey(dataKeyId))
            {
                return false;
            }

            if (_byScope.Count >= MaxEntries)
            {
                var first = _byScope.Values.MinBy(e => e.Expires);
                if (first is not null)
                {
                    EvictLocked(first);
                }
            }

            var copy = GC.AllocateArray<byte>(key.Length, pinned: true);
            key.CopyTo(copy);
            var entry = new Entry(scope, dataKeyId, copy, now + _ttl);
            _byScope[scope] = entry;
            _byId[dataKeyId] = entry;
            return true;
        }
    }

    /// <summary>Evicts the project's entry and records its tombstone until now plus the TTL.</summary>
    public void Remove(ProjectId project)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (_byScope.TryGetValue(SecretScope.ForProject(project), out var entry))
            {
                EvictLocked(entry);
            }

            if (_ttl > TimeSpan.Zero)
            {
                _tombstones[project] = now + _ttl;
            }
        }
    }

    /// <summary>The entry's key array, for tests that check it was zeroed.</summary>
    internal byte[]? KeyArrayOf(Guid dataKeyId) => _byId.TryGetValue(dataKeyId, out var entry) ? entry.Key : null;

    private bool TryRent(Entry? entry, out Lease lease)
    {
        lease = default;
        if (entry is null)
        {
            return false;
        }

        if (_time.GetUtcNow() >= entry.Expires)
        {
            lock (_gate)
            {
                EvictLocked(entry);
            }

            return false;
        }

        lock (entry.Sync)
        {
            if (entry.Evicted)
            {
                return false;
            }

            entry.Leases++;
        }

        lease = new Lease(entry);
        return true;
    }

    private void Sweep(DateTimeOffset now)
    {
        foreach (var entry in _byScope.Values.Where(e => now >= e.Expires).ToList())
        {
            EvictLocked(entry);
        }

        foreach (var project in _tombstones.Where(t => t.Value <= now).Select(t => t.Key).ToList())
        {
            _tombstones.Remove(project);
        }
    }

    private void EvictLocked(Entry entry)
    {
        _byScope.TryRemove(new KeyValuePair<SecretScope, Entry>(entry.Scope, entry));
        _byId.TryRemove(new KeyValuePair<Guid, Entry>(entry.Id, entry));
        lock (entry.Sync)
        {
            entry.Evicted = true;
            if (entry.Leases == 0)
            {
                CryptographicOperations.ZeroMemory(entry.Key);
            }
        }
    }

    /// <summary>A rented entry. Dispose it once the operation that uses the key is done.</summary>
    public readonly struct Lease : IDisposable
    {
        private readonly Entry? _entry;

        internal Lease(Entry entry) => _entry = entry;

        public Guid Id => _entry!.Id;

        public SecretScope Scope => _entry!.Scope;

        public ReadOnlySpan<byte> Key => _entry!.Key;

        internal byte[] KeyArray => _entry!.Key;

        public void Dispose()
        {
            if (_entry is not { } entry)
            {
                return;
            }

            lock (entry.Sync)
            {
                entry.Leases--;
                if (entry.Evicted && entry.Leases == 0)
                {
                    CryptographicOperations.ZeroMemory(entry.Key);
                }
            }
        }
    }

    internal sealed class Entry(SecretScope scope, Guid id, byte[] key, DateTimeOffset expires)
    {
        public Lock Sync { get; } = new();

        public SecretScope Scope { get; } = scope;

        public Guid Id { get; } = id;

        public byte[] Key { get; } = key;

        public DateTimeOffset Expires { get; } = expires;

        public int Leases { get; set; }

        public bool Evicted { get; set; }
    }
}
