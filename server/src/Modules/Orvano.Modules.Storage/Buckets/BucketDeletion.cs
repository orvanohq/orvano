using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Storage.Blobs;
using Orvano.Modules.Storage.Cleanup;
using Orvano.Modules.Storage.Persistence;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Buckets;

/// <summary>
/// The one bucket delete (spec 0041; spec 0067, AC-12): <c>bucket.delete</c> and an approved <c>bucket_delete</c> both run
/// it on a bucket they locked, in their open transaction, as the request's caller.
/// </summary>
internal sealed class BucketDeletion(ITenantContext tenant, IOutboxWriter outbox, IAuditWriter audit, IJobQueue queue, IDryRunContext dryRun, TimeProvider time)
{
    /// <summary>
    /// Deletes the locked bucket's files and row, queues its blobs' removal and writes <c>bucket.deleted</c> with its audit
    /// row; with <paramref name="approvalId"/> the event and the diff name the approval. The caller commits.
    /// </summary>
    public async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BucketRecord bucket, ApprovalId? approvalId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bucket);
        var projectId = StorageSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        long fileCount;
        await using (var delete = new NpgsqlCommand("""
            WITH gone AS (DELETE FROM storage.files WHERE bucket_id = $1 RETURNING 1)
            SELECT count(*) FROM gone
            """, connection, transaction))
        {
            delete.Parameters.Add(new NpgsqlParameter { Value = bucket.Id.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            fileCount = (long)(await delete.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
        }

        await using (var delete = new NpgsqlCommand("DELETE FROM storage.buckets WHERE id = $1", connection, transaction))
        {
            delete.Parameters.Add(new NpgsqlParameter { Value = bucket.Id.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var prefix = BucketPrefix.Of(projectId, bucket.Id);
        if (dryRun.Active)
        {
            dryRun.RecordFile(prefix.Path, "delete");
        }

        await queue.EnqueueAsync(connection, transaction, StorageJobs.DeleteBlobs, DeleteBlobs.Bucket(projectId, bucket.Id),
            new EnqueueOptions { DedupeKey = $"storage.delete_blobs:{bucket.Id}", OrganizationId = tenant.OrganizationId, ProjectId = projectId },
            cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, BucketDeleted.Definition, tenant.OrganizationId, projectId, null,
            new BucketDeleted(bucket.Id, bucket.Name, fileCount, approvalId), now, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<(string Name, object? Value)> before = approvalId is { } approval
            ? [.. bucket.Fields(), ("file_count", fileCount), ("approval_id", approval.ToString())]
            : [.. bucket.Fields(), ("file_count", fileCount)];
        await audit.WriteAsync(connection, transaction, new AuditEntry(BucketDeleted.Type, "bucket", bucket.Id.ToString(),
            AuditDiff.Of(before, null), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>How many files the bucket holds and their bytes, in the open transaction.</summary>
    public static async Task<(long Files, long Bytes)> CountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BucketId bucketId,
        CancellationToken cancellationToken)
    {
        await using var count = new NpgsqlCommand("SELECT count(*), coalesce(sum(size), 0)::bigint FROM storage.files WHERE bucket_id = $1", connection, transaction);
        count.Parameters.Add(new NpgsqlParameter { Value = bucketId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        await using var reader = await count.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>The digest of a bucket as a person is shown it (spec 0067, AC-11): its ID, name, file count and byte total.</summary>
    public static byte[] Digest(BucketId id, string name, long files, long bytes) =>
        ApprovalDigests.OfDelete(ApprovalKinds.BucketDelete, id.ToString(), name, files, bytes);

    /// <summary>The bucket by ID in the open transaction's project, locked for update, or <see langword="null"/>.</summary>
    public static Task<BucketRecord?> FindByIdAsync(StorageDbContext db, BucketId id, CancellationToken cancellationToken) =>
        db.Buckets.FromSql($"SELECT * FROM storage.buckets WHERE id = {id.Value} FOR UPDATE").AsNoTracking().SingleOrDefaultAsync(cancellationToken);
}
