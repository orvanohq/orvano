using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Uploads;

/// <summary>
/// The SQL on <c>storage.uploads</c> (spec 0045). Every change after the lease claim names the lease, so a writer whose
/// lease lapsed can no longer move the offset (AC-11). Each call runs in its own short transaction with the project
/// wall set, except <see cref="FindAsync"/>, which runs in the caller's.
/// </summary>
internal static class UploadStore
{
    /// <summary>How long a claimed lease lasts unless renewed.</summary>
    public static readonly TimeSpan LeaseLifetime = TimeSpan.FromSeconds(60);

    /// <summary>How often a writer renews its lease.</summary>
    public static readonly TimeSpan LeaseRenewal = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The upload in the open transaction's project, in the named bucket, made by <paramref name="creator"/> and not
    /// expired, or <see langword="null"/> for anything else (AC-6): a malformed ID, another caller's, another bucket's,
    /// an expired one, one whose bucket is gone.
    /// </summary>
    public static async Task<(UploadRecord Upload, BucketRecord Bucket)?> FindAsync(StorageDbContext db, ProjectId projectId, string bucketName, string uploadId,
        UploadCreator? creator, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (creator is not { } owner || !UploadId.TryParse(uploadId, null, out var id))
        {
            return null;
        }

        var bucket = await BucketEndpoints.FindAsync(db, bucketName, tracked: false, cancellationToken).ConfigureAwait(false);
        if (bucket is null)
        {
            return null;
        }

        var (idValue, bucketValue, projectValue) = (id.Value, bucket.Id.Value, projectId.Value);
        var upload = await db.Uploads
            .FromSql($"""
                SELECT * FROM storage.uploads
                WHERE id = {idValue} AND project_id = {projectValue} AND bucket_id = {bucketValue}
                  AND creator_type = {owner.Type} AND creator_id = {owner.Id}
                """)
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return upload is null || upload.ExpiresAt <= now ? null : (upload, bucket);
    }

    /// <summary>Reads the row again by ID alone, locked <c>FOR UPDATE</c>, in the caller's transaction.</summary>
    public static Task<UploadRecord?> LockAsync(StorageDbContext db, UploadId id, CancellationToken cancellationToken)
    {
        var idValue = id.Value;
        return db.Uploads.FromSql($"SELECT * FROM storage.uploads WHERE id = {idValue} FOR UPDATE").AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Claims the lease in one statement (AC-11): only when the row is receiving, its offset equals
    /// <paramref name="offset"/> and no live lease holds it. Answers whether it was claimed.
    /// </summary>
    public static async Task<bool> ClaimAsync(StorageDbContext db, ICallerDatabase callers, UploadId id, long offset, Guid lease, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var (idValue, until) = (id.Value, now + LeaseLifetime);
        await using var transaction = await StorageSql.BeginAsync(db, callers, cancellationToken).ConfigureAwait(false);
        var claimed = await db.Database.ExecuteSqlAsync($"""
            UPDATE storage.uploads SET lease_id = {lease}, lease_until = {until}, updated_at = {now}
            WHERE id = {idValue} AND state = 'receiving' AND received = {offset}
              AND (lease_id IS NULL OR lease_until <= {now})
            """, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return claimed == 1;
    }

    /// <summary>
    /// Records the stored offset and the new expiry under the lease, keeping the lease (AC-12). Answers false when the row
    /// no longer names this lease. Runs with no request cancellation.
    /// </summary>
    public static async Task<bool> RecordAsync(StorageDbContext db, ICallerDatabase callers, UploadId id, Guid lease, long received, DateTimeOffset expiresAt,
        DateTimeOffset now)
    {
        var idValue = id.Value;
        await using var transaction = await StorageSql.BeginAsync(db, callers, CancellationToken.None).ConfigureAwait(false);
        var recorded = await db.Database.ExecuteSqlAsync($"""
            UPDATE storage.uploads SET received = {received}, expires_at = {expiresAt}, updated_at = {now}
            WHERE id = {idValue} AND state = 'receiving' AND lease_id = {lease}
            """, CancellationToken.None).ConfigureAwait(false);
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return recorded == 1;
    }

    /// <summary>Frees the lease if this writer still holds it.</summary>
    public static async Task ReleaseAsync(StorageDbContext db, ICallerDatabase callers, UploadId id, Guid lease)
    {
        var idValue = id.Value;
        await using var transaction = await StorageSql.BeginAsync(db, callers, CancellationToken.None).ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE storage.uploads SET lease_id = NULL, lease_until = NULL
            WHERE id = {idValue} AND lease_id = {lease}
            """, CancellationToken.None).ConfigureAwait(false);
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Deletes the row while this writer holds its lease (a refusal that ends the upload). Answers whether it did.</summary>
    public static async Task<bool> DeleteLeasedAsync(StorageDbContext db, ICallerDatabase callers, UploadId id, Guid lease)
    {
        var idValue = id.Value;
        await using var transaction = await StorageSql.BeginAsync(db, callers, CancellationToken.None).ConfigureAwait(false);
        var deleted = await db.Database.ExecuteSqlAsync($"DELETE FROM storage.uploads WHERE id = {idValue} AND lease_id = {lease}",
            CancellationToken.None).ConfigureAwait(false);
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return deleted == 1;
    }

    /// <summary>
    /// Renews a lease from its own connection, since the request's context may be busy (AC-11). Answers false when the row
    /// no longer names the lease or the database cannot be reached.
    /// </summary>
    public static async Task<bool> RenewAsync(NpgsqlDataSource database, ProjectId projectId, UploadId id, Guid lease, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await StorageSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            await using var renew = new NpgsqlCommand(
                "UPDATE storage.uploads SET lease_until = $1 WHERE id = $2 AND lease_id = $3 AND state = 'receiving'", connection, transaction);
            renew.Parameters.Add(new NpgsqlParameter { Value = now + LeaseLifetime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            renew.Parameters.Add(new NpgsqlParameter { Value = id.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            renew.Parameters.Add(new NpgsqlParameter { Value = lease, NpgsqlDbType = NpgsqlDbType.Uuid });
            var renewed = await renew.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return renewed == 1;
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
        {
            return false;
        }
    }

    /// <summary>The open uploads that count against the caps of AC-14, in the caller's transaction, after the advisory lock.</summary>
    public static async Task<(long Mine, long Project, long PendingBytes)> CountOpenAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ProjectId projectId, UploadCreator creator, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var count = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE creator_type = $2 AND creator_id = $3), count(*), coalesce(sum(length), 0)::bigint
            FROM storage.uploads
            WHERE project_id = $1 AND state = 'receiving' AND expires_at > $4
            """, connection, transaction);
        count.Parameters.Add(new NpgsqlParameter { Value = projectId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        count.Parameters.Add(new NpgsqlParameter { Value = creator.Type, NpgsqlDbType = NpgsqlDbType.Text });
        count.Parameters.Add(new NpgsqlParameter { Value = creator.Id, NpgsqlDbType = NpgsqlDbType.Uuid });
        count.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await using var reader = await count.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    /// <summary>When an upload expires if it moves now (AC-10): the idle lifetime from now, never past the max lifetime from its create.</summary>
    public static DateTimeOffset ExpiryOf(DateTimeOffset createdAt, DateTimeOffset now, UploadOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var idle = now + options.IdleLifetime;
        var max = createdAt + options.MaxLifetime;
        return idle < max ? idle : max;
    }
}
