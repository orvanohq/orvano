using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;

namespace Orvano.Infrastructure.Secrets;

/// <summary>The secrets job kinds.</summary>
internal static class SecretsJobs
{
    /// <summary><c>secrets.rewrap</c>: rewraps every data key with the current master key (spec 0009, "Master key rotation").</summary>
    public static readonly JobDefinition<NoPayload> Rewrap = new("secrets.rewrap", PipelineJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });
}

/// <summary>A test seam: called after each committed batch of the rewrap job with the batch's row count. Null in production.</summary>
internal sealed class RewrapJobHooks
{
    public Func<int, CancellationToken, Task>? AfterBatch { get; set; }
}

/// <summary>
/// <c>secrets.rewrap</c>: walks <c>core.data_keys</c> once by keyset and rewraps each key not wrapped by the current
/// master key, in batches of <c>Secrets:RewrapBatchSize</c>. The data key itself never changes, and no secret value is
/// touched. A damaged row is logged and skipped.
/// </summary>
internal sealed partial class RewrapDataKeysJob(
    DataKeyStore store,
    MasterKeyring ring,
    IAuditWriter audit,
    TimeProvider time,
    IOptions<SecretsOptions> options,
    SecretsMetrics metrics,
    RewrapJobHooks hooks,
    ILogger<RewrapDataKeysJob> logger) : IJobHandler<NoPayload>
{
    internal static readonly TimeSpan LockedRetry = TimeSpan.FromSeconds(30);

    private const string Batch = """
        SELECT id, project_id, wrapped_key, master_key_id FROM core.data_keys
        WHERE master_key_id <> $1 AND id > $2
        ORDER BY id
        LIMIT $3
        FOR UPDATE SKIP LOCKED
        """;

    private const string Update = "UPDATE core.data_keys SET wrapped_key = $2, master_key_id = $3, rewrapped_at = $4 WHERE id = $1";

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var current = ring.CurrentId;
        var last = Guid.Empty;
        var rewrapped = 0L;
        var damaged = new List<Guid>();
        await using var connection = await store.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        while (true)
        {
            var rows = new List<(Guid Id, Guid? Project, byte[] Wrapped, string MasterKeyId)>();
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (var select = new NpgsqlCommand(Batch, connection, transaction))
            {
                select.Parameters.Add(DataKeyStore.Text(current));
                select.Parameters.Add(DataKeyStore.Uuid(last));
                select.Parameters.Add(new NpgsqlParameter { Value = options.Value.RewrapBatchSize, NpgsqlDbType = NpgsqlDbType.Integer });
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    rows.Add((reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), (byte[])reader.GetValue(2), reader.GetString(3)));
                }
            }

            if (rows.Count == 0)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                break;
            }

            var batchRewrapped = 0;
            foreach (var row in rows)
            {
                var scope = SecretScope.FromProjectColumn(row.Project);
                byte[] key;
                try
                {
                    key = store.Unwrap(row.MasterKeyId, row.Id, scope, row.Wrapped);
                }
                catch (SecretProtectionException exception)
                {
                    LogDamaged(logger, row.Id, SecretProtectionException.Describe(exception.Reason));
                    damaged.Add(row.Id);
                    continue;
                }

                try
                {
                    var now = time.GetUtcNow();
                    await using (var update = new NpgsqlCommand(Update, connection, transaction))
                    {
                        update.Parameters.Add(DataKeyStore.Uuid(row.Id));
                        update.Parameters.Add(DataKeyStore.Bytes(ring.Wrap(row.Id, scope, key)));
                        update.Parameters.Add(DataKeyStore.Text(current));
                        update.Parameters.Add(WriterGuard.Time(now));
                        await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }

                    var diff = SecretAudit.Diff(new JsonObject { ["master_key_id"] = row.MasterKeyId }, new JsonObject { ["master_key_id"] = current });
                    await audit.WriteAsync(connection, transaction, new AuditEntry(SecretAudit.Rewrapped, SecretAudit.TargetType, row.Id.ToString("D"), diff, null, scope.ProjectId, now), cancellationToken).ConfigureAwait(false);
                    batchRewrapped++;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(key);
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            last = rows[^1].Id;
            rewrapped += batchRewrapped;
            metrics.Rewrapped(batchRewrapped);
            metrics.Stale(await store.CountStaleAsync(connection, cancellationToken).ConfigureAwait(false));
            if (hooks.AfterBatch is { } afterBatch)
            {
                await afterBatch(rows.Count, cancellationToken).ConfigureAwait(false);
            }
        }

        // No SKIP LOCKED here: a row a concurrent create or delete held is counted, and the job comes back for it.
        var stale = await store.CountStaleAsync(connection, cancellationToken).ConfigureAwait(false);
        metrics.Stale(stale);
        if (stale > damaged.Count)
        {
            throw new JobRetryException(LockedRetry);
        }

        if (stale == 0)
        {
            var removable = string.Join(", ", ring.PreviousIds);
            LogFinished(logger, rewrapped, current, removable.Length == 0 ? "none" : removable);
            return;
        }

        LogFinishedDamaged(logger, damaged.Count, string.Join(", ", damaged.Select(id => id.ToString("D"))));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Data key {DataKeyId} could not be rewrapped ({Reason}); it is skipped")]
    private static partial void LogDamaged(ILogger logger, Guid dataKeyId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Master key rotation finished: {Count} data keys now use master key {MasterKeyId}. These previous master keys can be removed: {Removable}.")]
    private static partial void LogFinished(ILogger logger, long count, string masterKeyId, string removable);

    [LoggerMessage(Level = LogLevel.Error, Message = "Master key rotation finished with {Count} damaged data keys: {DataKeyIds}. Keep the previous master keys until they are dealt with.")]
    private static partial void LogFinishedDamaged(ILogger logger, int count, string dataKeyIds);
}
