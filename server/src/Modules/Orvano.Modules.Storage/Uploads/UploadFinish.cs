using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Storage.Access;
using Orvano.Modules.Storage.Blobs;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Files;
using Orvano.Modules.Storage.Persistence;
using Orvano.Wire.Events;
using Changes = Orvano.Modules.Storage.Files.FileEndpoints.Changes;

namespace Orvano.Modules.Storage.Uploads;

/// <summary>
/// The finish of a resumable upload (spec 0045, AC-8): the request that brings the offset to the length reads the whole
/// partial blob once (size, SHA-256, first bytes), then in one storage transaction holds the project and the bucket,
/// decides again on the locked rows exactly as the one request upload does, inserts the file, writes
/// <c>storage.file.created</c> and its audit row, marks the upload finished and moves the blob into place before the
/// commit. A refusal deletes the upload; any other failure moves the blob back and leaves the upload one byte short,
/// so the client sends its last chunk again.
/// </summary>
internal static partial class UploadFinish
{
    /// <summary>A finish's outcome: the finished upload, its bucket and file, or the problem that answers instead.</summary>
    internal sealed record Outcome(UploadRecord? Upload, BucketRecord? Bucket, FileRecord? File, ProblemResult? Problem);

    /// <summary>
    /// Finishes <paramref name="upload"/> under <paramref name="lease"/>, which the caller holds and renews (or, for a zero
    /// length create, claimed in its insert). Always ends with the lease released or the row gone.
    /// </summary>
    public static async Task<Outcome> RunAsync(HttpContext context, Changes changes, NpgsqlDataSource database, ILogger<StorageMetrics> logger, UploadRecord upload,
        BucketRecord bucket, Guid lease, CancellationToken cancellationToken, UploadAppend.LeaseRenewal? renewal = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        var key = new UploadKey(upload.ProjectId, upload.BucketId, upload.Id);
        var db = changes.Db;
        var released = false;
        UploadAppend.LeaseRenewal? own = null;
        if (renewal is null)
        {
            // A zero length create holds no renewal of its own yet; the hash of an empty blob is quick, but keep the rule.
            own = new UploadAppend.LeaseRenewal(database, changes, upload, lease, logger);
        }

        try
        {
            BlobDigest? digest;
            try
            {
                if (upload.Length == 0)
                {
                    await changes.Blobs.AppendAsync(key, 0, Stream.Null, 0, CancellationToken.None).ConfigureAwait(false);
                }

                digest = await changes.Blobs.HashAsync(key, CancellationToken.None).ConfigureAwait(false);
            }
            catch (BlobStoreUnavailableException exception)
            {
                return new Outcome(null, null, null, StorageErrors.Unavailable.Problem(exception.Message));
            }

            if (digest is null || digest.Size != upload.Length)
            {
                await UploadAppend.EndAsync(changes, upload, lease).ConfigureAwait(false);
                released = true;
                return new Outcome(null, null, null, UploadEndpoints.NotFound(upload.Id.ToString()));
            }

            var mimeType = MimeTypes.Decide(digest.Head, upload.DeclaredType);
            var projectId = upload.ProjectId;
            var fileKey = new BlobKey(projectId, upload.BucketId, Guid.CreateVersion7());
            var moved = false;
            ProblemResult? refusal = null;
            try
            {
                await using var transaction = await StorageSql.BeginAsync(db, changes.Callers, cancellationToken).ConfigureAwait(false);
                var (connection, raw) = StorageSql.Raw(db, transaction);
                var held = await FileEndpoints.HoldAsync(changes, connection, raw, bucket, cancellationToken).ConfigureAwait(false);
                var heldBucket = held.Bucket;
                var (limit, source) = heldBucket is null ? (0, "") : UploadEndpoints.FileLimit(heldBucket, changes.Settings);
                refusal = held.Problem
                    ?? (!StorageAccess.CanCreate(changes.Caller, heldBucket!, upload.OwnerId?.Value)
                        ? FileLookup.Denied($"You may not upload files to the bucket '{bucket.Name}'. The upload was deleted.")
                        : digest.Size > limit
                            ? UploadEndpoints.TooLarge(limit, source)
                            : !MimeTypes.IsAllowed(mimeType, heldBucket!.AllowedMimeTypes)
                                ? StorageErrors.MimeTypeNotAllowed.Problem(
                                    $"The file's type is {mimeType}, which the bucket {bucket.Name} does not allow ({string.Join(", ", heldBucket.AllowedMimeTypes)}). The upload was deleted.")
                                : null);
                if (refusal is not null)
                {
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var row = await UploadStore.LockAsync(db, upload.Id, cancellationToken).ConfigureAwait(false);
                    if (row is null || row.IsFinished || row.LeaseId != lease)
                    {
                        // Another writer took over a lapsed lease, or the row is gone: this request no longer owns the finish.
                        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        released = true;
                        return new Outcome(null, null, null, row is null ? UploadEndpoints.NotFound(upload.Id.ToString())
                            : row.IsFinished ? UploadEndpoints.Finished(row) : UploadEndpoints.Busy());
                    }

                    var now = changes.Time.GetUtcNow();
                    var file = FileRecord.Create(projectId, upload.BucketId, upload.Name, new StoredBytes(fileKey.BlobId, digest.Size, mimeType, digest.Sha256),
                        upload.OwnerId, upload.Metadata, now);
                    db.Files.Add(file);
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    var body = StoredFile.From(file, heldBucket!);
                    await changes.WriteEventAsync(connection, raw, StoredFileCreated.Definition, projectId, heldBucket!.Name,
                        new StoredFileCreated(body.ToEvent()), now, cancellationToken).ConfigureAwait(false);
                    await changes.Audit.WriteAsync(connection, raw, new AuditEntry(StoredFileCreated.Type, "file", file.Id.ToString(),
                        AuditDiff.Of(null, file.Fields()), changes.Organization, projectId, now, changes.Anonymous), cancellationToken).ConfigureAwait(false);

                    var (idValue, fileValue, length) = (upload.Id.Value, file.Id.Value, upload.Length);
                    var expiresAt = now + changes.Settings.Uploads.IdleLifetime;
                    await db.Database.ExecuteSqlAsync($"""
                        UPDATE storage.uploads
                        SET state = 'finished', file_id = {fileValue}, received = {length}, lease_id = NULL, lease_until = NULL,
                            expires_at = {expiresAt}, updated_at = {now}
                        WHERE id = {idValue}
                        """, cancellationToken).ConfigureAwait(false);

                    if (changes.DryRun.Active)
                    {
                        changes.DryRun.RecordFile(fileKey.Path, "create");
                    }
                    else
                    {
                        await changes.Blobs.CommitUploadAsync(key, fileKey, CancellationToken.None).ConfigureAwait(false);
                        moved = true;
                    }

                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    db.ChangeTracker.Clear();
                    released = true;
                    changes.Metrics.Upload("created");
                    changes.Metrics.Stored(digest.Size);
                    changes.Metrics.Resumable("finished");
                    var finished = await ReadAsync(changes, upload).ConfigureAwait(false) ?? upload;
                    return new Outcome(finished, heldBucket, file, null);
                }
            }
            catch (Exception exception) when (exception is DbUpdateException or NpgsqlException or BlobStoreUnavailableException or TimeoutException)
            {
                db.ChangeTracker.Clear();
                if (moved)
                {
                    await MoveBackAsync(changes, logger, fileKey, key).ConfigureAwait(false);
                }

                return new Outcome(null, null, null, StorageErrors.Unavailable.Problem(
                    "The file could not be stored just now; the upload still misses its last byte. Ask HEAD and send the last chunk again."));
            }
            catch
            {
                db.ChangeTracker.Clear();
                if (moved)
                {
                    await MoveBackAsync(changes, logger, fileKey, key).ConfigureAwait(false);
                }

                throw;
            }

            // A refusal on the locked rows ends the upload and its bytes.
            await UploadAppend.EndAsync(changes, upload, lease).ConfigureAwait(false);
            released = true;
            return new Outcome(null, null, null, refusal);
        }
        finally
        {
            if (own is not null)
            {
                await own.StopAsync().ConfigureAwait(false);
                own.Dispose();
            }

            if (!released)
            {
                await UploadStore.ReleaseAsync(db, changes.Callers, upload.Id, lease).ConfigureAwait(false);
            }
        }
    }

    private static async Task<UploadRecord?> ReadAsync(Changes changes, UploadRecord upload)
    {
        await using var transaction = await StorageSql.BeginAsync(changes.Db, changes.Callers, CancellationToken.None).ConfigureAwait(false);
        var idValue = upload.Id.Value;
        var row = await changes.Db.Uploads.FromSql($"SELECT * FROM storage.uploads WHERE id = {idValue}").AsNoTracking()
            .FirstOrDefaultAsync(CancellationToken.None).ConfigureAwait(false);
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return row;
    }

    private static async Task MoveBackAsync(Changes changes, ILogger logger, BlobKey fileKey, UploadKey key)
    {
        try
        {
            await changes.Blobs.UncommitUploadAsync(fileKey, key, CancellationToken.None).ConfigureAwait(false);
        }
        catch (BlobStoreUnavailableException exception)
        {
            LogMoveBackFailed(logger, key.UploadId.ToString(), exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not move the bytes of upload {UploadId} back after its finish failed; the client must start over")]
    private static partial void LogMoveBackFailed(ILogger logger, string uploadId, Exception exception);
}
