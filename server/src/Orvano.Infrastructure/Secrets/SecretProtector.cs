using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Secrets;

/// <summary>
/// The scoped <see cref="ISecretProtector"/> (spec 0009, "Protect" and "Unprotect"). It holds the request's throwaway
/// dry run keys and zeroes them when the scope ends.
/// </summary>
internal sealed partial class SecretProtector(
    DatabaseReadiness readiness,
    DataKeyStore store,
    DataKeyCache cache,
    MasterKeyring ring,
    IDryRunContext dryRun,
    TenantContextHolder tenant,
    IAuditWriter audit,
    IServiceScopeFactory scopes,
    TimeProvider time,
    SecretsMetrics metrics,
    ILogger<SecretProtector> logger) : ISecretProtector, IDisposable
{
    private readonly Dictionary<SecretScope, LoadedDataKey> _throwaway = [];
    private readonly Lock _lock = new();
    private bool _disposed;

    /// <summary>The request's throwaway dry run keys, for tests that check they are zeroed.</summary>
    internal IReadOnlyList<byte[]> ThrowawayKeys
    {
        get
        {
            lock (_lock)
            {
                return [.. _throwaway.Values.Select(k => k.Key)];
            }
        }
    }

    public async Task<byte[]> ProtectAsync(SecretScope scope, string purpose, SecretValue value, string? context, CancellationToken cancellationToken)
    {
        readiness.ThrowIfNotReady();
        SecretFormat.RequireScope(scope);
        SecretFormat.RequirePurpose(purpose);
        SecretFormat.RequireContext(context);
        ArgumentNullException.ThrowIfNull(value);

        var plaintext = SecretFormat.Utf8.GetBytes(value.Reveal());
        try
        {
            using var key = await KeyForProtectAsync(scope, cancellationToken).ConfigureAwait(false);
            var result = SecretFormat.Seal(key.Id, key.Key, scope, purpose, context, plaintext);
            metrics.Operation("protect", "ok");
            return result;
        }
        catch (SecretProtectionException exception)
        {
            metrics.Operation("protect", SecretProtectionException.Describe(exception.Reason));
            throw SecretProtectionException.For(exception.Reason, scope, purpose, null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public async Task<SecretValue> UnprotectAsync(SecretScope scope, string purpose, ReadOnlyMemory<byte> protectedValue, string? context, CancellationToken cancellationToken)
    {
        readiness.ThrowIfNotReady();
        SecretFormat.RequireScope(scope);
        SecretFormat.RequirePurpose(purpose);
        SecretFormat.RequireContext(context);

        Guid? id = null;
        try
        {
            id = SecretFormat.DataKeyIdOf(protectedValue.Span) ?? throw new SecretProtectionException(SecretFailure.UnknownFormat, "unknown format");
            using var key = await KeyForUnprotectAsync(id.Value, cancellationToken).ConfigureAwait(false)
                ?? throw new SecretProtectionException(SecretFailure.KeyNotFound, "key not found");

            // A key of another scope never decrypts: the bound data would differ anyway, and this says so without trying.
            if (key.Scope != scope || !SecretFormat.TryOpen(key.Key, scope, purpose, context, protectedValue.Span, out var plaintext))
            {
                throw new SecretProtectionException(SecretFailure.AuthenticationFailed, "authentication failed");
            }

            try
            {
                var value = new SecretValue(SecretFormat.Utf8.GetString(plaintext));
                metrics.Operation("unprotect", "ok");
                return value;
            }
            catch (Exception exception) when (exception is DecoderFallbackException or ArgumentException)
            {
                throw new SecretProtectionException(SecretFailure.UnknownFormat, "unknown format");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (SecretProtectionException exception)
        {
            metrics.Operation("unprotect", SecretProtectionException.Describe(exception.Reason));
            if (exception.Reason != SecretFailure.MasterKeyMissing)
            {
                // A missing master key was logged at Error by the store.
                LogUnprotectFailed(logger, SecretProtectionException.Describe(exception.Reason), scope.ToString(), purpose, id);
            }

            throw SecretProtectionException.For(exception.Reason, scope, purpose, id);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var key in _throwaway.Values)
            {
                CryptographicOperations.ZeroMemory(key.Key);
            }

            _throwaway.Clear();
        }
    }

    private async Task<KeyHandle> KeyForProtectAsync(SecretScope scope, CancellationToken cancellationToken)
    {
        if (cache.TryRent(scope, out var lease))
        {
            return KeyHandle.Leased(lease);
        }

        lock (_lock)
        {
            if (_throwaway.TryGetValue(scope, out var throwaway))
            {
                return KeyHandle.Borrowed(throwaway);
            }
        }

        if (await store.FindByScopeAsync(scope, cancellationToken).ConfigureAwait(false) is { } loaded)
        {
            cache.Offer(loaded.Scope, loaded.Id, loaded.Key);
            return KeyHandle.Owned(loaded);
        }

        if (dryRun.Active)
        {
            // Nothing is written: the key lives for this request only and is never cached.
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_throwaway.TryGetValue(scope, out var throwaway))
                {
                    throwaway = new LoadedDataKey(Guid.CreateVersion7(), scope, SecretFormat.NewDataKey());
                    _throwaway[scope] = throwaway;
                }

                return KeyHandle.Borrowed(throwaway);
            }
        }

        return await CreateAsync(scope, cancellationToken).ConfigureAwait(false);
    }

    private async Task<KeyHandle?> KeyForUnprotectAsync(Guid dataKeyId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_throwaway.Values.FirstOrDefault(k => k.Id == dataKeyId) is { } throwaway)
            {
                return KeyHandle.Borrowed(throwaway);
            }
        }

        if (cache.TryRent(dataKeyId, out var lease))
        {
            return KeyHandle.Leased(lease);
        }

        if (await store.FindByIdAsync(dataKeyId, cancellationToken).ConfigureAwait(false) is not { } loaded)
        {
            return null;
        }

        cache.Offer(loaded.Scope, loaded.Id, loaded.Key);
        return KeyHandle.Owned(loaded);
    }

    // Spec 0009, Protect step 2.4: its own short transaction on its own connection, committed with a plain commit (no
    // outbox event, no idempotency mark), and offered to the cache only after the commit.
    private async Task<KeyHandle> CreateAsync(SecretScope scope, CancellationToken cancellationToken)
    {
        var key = SecretFormat.NewDataKey();
        try
        {
            var id = Guid.CreateVersion7();
            var now = time.GetUtcNow();
            var wrapped = ring.Wrap(id, scope, key);
            var masterKeyId = ring.CurrentId;

            await using var connection = await store.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            bool inserted;
            await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
            {
                await using (var insert = new NpgsqlCommand(DataKeyStore.Insert, connection, transaction))
                {
                    insert.Parameters.Add(DataKeyStore.Uuid(id));
                    insert.Parameters.Add(DataKeyStore.Uuid(scope.ProjectId?.Value));
                    insert.Parameters.Add(DataKeyStore.Bytes(wrapped));
                    insert.Parameters.Add(DataKeyStore.Text(masterKeyId));
                    insert.Parameters.Add(WriterGuard.Time(now));
                    inserted = await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
                }

                if (inserted)
                {
                    var diff = SecretAudit.Diff(null, new JsonObject { ["scope"] = scope.KindName, ["master_key_id"] = masterKeyId });
                    await WriteCreatedAuditAsync(connection, transaction, new AuditEntry(SecretAudit.Created, SecretAudit.TargetType, id.ToString("D"), diff, null, scope.ProjectId, now), cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (inserted)
            {
                metrics.Created(scope);
                cache.Offer(scope, id, key);
                var handle = KeyHandle.Owned(new LoadedDataKey(id, scope, key));
                key = [];
                return handle;
            }

            // Another caller made the key first: use the winner's.
            var winner = await store.FindByScopeAsync(connection, null, scope, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The data key row was neither inserted nor found.");
            cache.Offer(winner.Scope, winner.Id, winner.Key);
            return KeyHandle.Owned(winner);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    // The caller's actor when one is set; otherwise (a startup task, code before sign in) the system, in a child scope.
    private async Task WriteCreatedAuditAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AuditEntry entry, CancellationToken cancellationToken)
    {
        if (tenant.IsSet)
        {
            await audit.WriteAsync(connection, transaction, entry with { OrganizationId = tenant.OrganizationId }, cancellationToken).ConfigureAwait(false);
            return;
        }

        var child = scopes.CreateAsyncScope();
        await using (child.ConfigureAwait(false))
        {
            child.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
            await child.ServiceProvider.GetRequiredService<IAuditWriter>().WriteAsync(connection, transaction, entry, cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A secret could not be opened: {Reason} (scope {Scope}, purpose {Purpose}, data key {DataKeyId})")]
    private static partial void LogUnprotectFailed(ILogger logger, string reason, string scope, string purpose, Guid? dataKeyId);

    /// <summary>A data key in use for one operation: a cache lease, a key this call owns, or a throwaway it borrows.</summary>
    private sealed class KeyHandle : IDisposable
    {
        private readonly byte[] _key;
        private readonly Action? _release;

        private KeyHandle(Guid id, SecretScope scope, byte[] key, Action? release)
        {
            Id = id;
            Scope = scope;
            _key = key;
            _release = release;
        }

        public Guid Id { get; }

        public SecretScope Scope { get; }

        public ReadOnlySpan<byte> Key => _key;

        public static KeyHandle Leased(DataKeyCache.Lease lease) => new(lease.Id, lease.Scope, lease.KeyArray, lease.Dispose);

        public static KeyHandle Owned(LoadedDataKey key) => new(key.Id, key.Scope, key.Key, () => CryptographicOperations.ZeroMemory(key.Key));

        public static KeyHandle Borrowed(LoadedDataKey key) => new(key.Id, key.Scope, key.Key, null);

        public void Dispose() => _release?.Invoke();
    }
}

/// <summary>The data key audit rows (spec 0009, "Audit rows"): no outbox event, a named exception to the outbox rule.</summary>
internal static class SecretAudit
{
    public const string TargetType = "data_key";
    public const string Created = "data_key.created";
    public const string Rewrapped = "data_key.rewrapped";
    public const string Deleted = "data_key.deleted";

    public static JsonElement Diff(JsonObject? before, JsonObject? after)
    {
        var diff = new JsonObject { ["before"] = before, ["after"] = after };
        using var document = JsonDocument.Parse(diff.ToJsonString());
        return document.RootElement.Clone();
    }
}

/// <summary>The scoped <see cref="ISecretKeys"/> (spec 0009, "Delete").</summary>
internal sealed class SecretKeys(
    DataKeyStore store,
    DataKeyCache cache,
    MasterKeyring ring,
    IDryRunContext dryRun,
    ITenantContext tenant,
    IAuditWriter audit) : ISecretKeys
{
    private const string Delete = "DELETE FROM core.data_keys WHERE project_id = $1 RETURNING id, master_key_id";
    private const string MarkDryRun = "SELECT set_config('orvano.dry_run', 'on', true)";

    public async Task<bool> DeleteProjectKeyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DateTimeOffset occurredAt, CancellationToken cancellationToken)
    {
        WriterGuard.RequireOpenTransaction(connection, transaction);
        if (projectId.Value == Guid.Empty)
        {
            throw new ArgumentException("A project ID is needed.", nameof(projectId));
        }

        if (dryRun.Active)
        {
            await using var mark = new NpgsqlCommand(MarkDryRun, connection, transaction);
            await mark.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        Guid id;
        string masterKeyId;
        await using (var delete = new NpgsqlCommand(Delete, connection, transaction))
        {
            delete.Parameters.Add(DataKeyStore.Uuid(projectId.Value));
            await using var reader = await delete.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            id = reader.GetGuid(0);
            masterKeyId = reader.GetString(1);
        }

        var diff = SecretAudit.Diff(new JsonObject { ["scope"] = "project", ["master_key_id"] = masterKeyId }, null);
        await audit.WriteAsync(connection, transaction, new AuditEntry(SecretAudit.Deleted, SecretAudit.TargetType, id.ToString("D"), diff, tenant.OrganizationId, projectId, occurredAt), cancellationToken).ConfigureAwait(false);

        if (!dryRun.Active)
        {
            cache.Remove(projectId);
        }

        return true;
    }

    public async Task<SecretKeyStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        await using var connection = await store.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var counts = await DataKeyStore.CountByMasterKeyAsync(connection, cancellationToken).ConfigureAwait(false);
        return new SecretKeyStatus(
            ring.CurrentId,
            counts.Values.Sum(),
            [.. ring.PreviousIds.Select(id => new MasterKeyUse(id, counts.GetValueOrDefault(id)))]);
    }
}
