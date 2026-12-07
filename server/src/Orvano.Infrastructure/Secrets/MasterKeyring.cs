using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Orvano.Infrastructure.Secrets;

/// <summary>
/// The master keys of this process and what is derived from them (spec 0009, "Keys and formats"): each key's ID and
/// wrapping key, and the request hash key of the current key. It reads the settings on first use, never while services
/// are registered, so contract mode never touches it. It is also the seam for a KMS later: wrap and unwrap by key ID.
/// </summary>
internal sealed class MasterKeyring(IOptions<SecretsOptions> options)
{
    private readonly Lazy<Ring> _ring = new(() => Ring.Load(options.Value), LazyThreadSafetyMode.ExecutionAndPublication);
    private readonly ConcurrentDictionary<string, byte[]> _keyedHashKeys = new(StringComparer.Ordinal);

    /// <summary>The ID of the current master key.</summary>
    public string CurrentId => _ring.Value.CurrentId;

    /// <summary>The IDs of the configured previous master keys, in the order given.</summary>
    public IReadOnlyList<string> PreviousIds => _ring.Value.PreviousIds;

    /// <summary>Whether this process has the master key with this ID.</summary>
    public bool Contains(string masterKeyId) => _ring.Value.WrappingKeys.ContainsKey(masterKeyId);

    /// <summary>Wraps a data key with the current master key's wrapping key.</summary>
    public byte[] Wrap(Guid dataKeyId, SecretScope scope, ReadOnlySpan<byte> dataKey)
    {
        var ring = _ring.Value;
        return SecretFormat.Wrap(ring.WrappingKeys[ring.CurrentId], dataKeyId, scope, dataKey);
    }

    /// <summary>
    /// Unwraps a data key wrapped by the named master key. Throws <see cref="SecretProtectionException"/>:
    /// <c>MasterKeyMissing</c>, <c>UnknownFormat</c> or <c>AuthenticationFailed</c>.
    /// </summary>
    public byte[] Unwrap(string masterKeyId, Guid dataKeyId, SecretScope scope, ReadOnlySpan<byte> wrapped)
    {
        if (!_ring.Value.WrappingKeys.TryGetValue(masterKeyId, out var wrappingKey))
        {
            throw SecretProtectionException.For(SecretFailure.MasterKeyMissing, scope, null, dataKeyId);
        }

        return SecretFormat.Unwrap(wrappingKey, dataKeyId, scope, wrapped);
    }

    /// <summary>A new HMAC-SHA256 keyed by the request hash key derived from the current master key (spec 0006, as amended).</summary>
    public IncrementalHash CreateRequestHash() => IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, _ring.Value.RequestHashKey);

    /// <summary>
    /// The key of one keyed hash purpose (spec 0021): HKDF-SHA256 from the current master key's keyed hash root with the
    /// label <c>orvano/keyed-hash/&lt;purpose&gt;/v1</c>, derived once per purpose and kept for the process.
    /// </summary>
    public byte[] KeyedHashKey(string purpose) => _keyedHashKeys.GetOrAdd(purpose, static (name, root) =>
    {
        var output = GC.AllocateArray<byte>(32, pinned: true);
        HKDF.DeriveKey(HashAlgorithmName.SHA256, root, output, [], Encoding.UTF8.GetBytes($"orvano/keyed-hash/{name}/v1"));
        return output;
    }, _ring.Value.KeyedHashRoot);

    private sealed record Ring(string CurrentId, IReadOnlyList<string> PreviousIds, IReadOnlyDictionary<string, byte[]> WrappingKeys, byte[] RequestHashKey, byte[] KeyedHashRoot)
    {
        public static Ring Load(SecretsOptions settings)
        {
            if (!MasterKeyMaterial.TryLoad(settings, out var material, out var error))
            {
                throw new OptionsValidationException(SecretsOptions.Section, typeof(SecretsOptions), [error!]);
            }

            using (material)
            {
                var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                var currentId = MasterKeyMaterial.IdOf(material!.Current);
                keys[currentId] = Derive(material.Current, "orvano/secrets/wrapping-key/v1"u8);
                var previous = new List<string>();
                foreach (var key in material.Previous)
                {
                    var id = MasterKeyMaterial.IdOf(key);
                    previous.Add(id);
                    keys[id] = Derive(key, "orvano/secrets/wrapping-key/v1"u8);
                }

                return new Ring(currentId, previous, keys, Derive(material.Current, "orvano/idempotency/request-hash/v1"u8),
                    Derive(material.Current, "orvano/keyed-hash/root/v1"u8));
            }
        }

        private static byte[] Derive(ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> label)
        {
            var output = GC.AllocateArray<byte>(32, pinned: true);
            HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, output, [], label);
            return output;
        }
    }
}
