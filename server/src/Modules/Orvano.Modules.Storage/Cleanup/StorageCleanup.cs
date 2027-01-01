using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Storage.Blobs;
using Orvano.Modules.Storage.Persistence;
using Orvano.Modules.Storage.Transforms;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Cleanup;

/// <summary>
/// Blobs to remove after a change commits (spec 0041): listed blob IDs of one bucket, or the whole bucket's folder; and
/// from spec 0045 the partial blobs of listed uploads. Queued in the change's own transaction, so a crash between the
/// commit and the delete loses nothing.
/// </summary>
internal sealed record DeleteBlobs(ProjectId ProjectId, BucketId BucketId, IReadOnlyList<Guid> BlobIds, bool WholeBucket, IReadOnlyList<Guid>? UploadIds = null)
{
    public static DeleteBlobs Bucket(ProjectId projectId, BucketId bucketId) => new(projectId, bucketId, [], true);

    public static DeleteBlobs Of(ProjectId projectId, BucketId bucketId, Guid blobId) => new(projectId, bucketId, [blobId], false);

    public static DeleteBlobs Upload(ProjectId projectId, BucketId bucketId, UploadId uploadId) => new(projectId, bucketId, [], false, [uploadId.Value]);
}

internal sealed record StorageProjectRef(ProjectId ProjectId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(DeleteBlobs))]
[JsonSerializable(typeof(StorageProjectRef))]
[JsonSerializable(typeof(References.DeleteRowFiles))]
[JsonSerializable(typeof(NoPayload))]
[JsonSerializable(typeof(Blobs.StoreMarker))]
internal sealed partial class StorageJsonContext : JsonSerializerContext;

internal static class StorageJobs
{
    /// <summary>Every day at 04:20 UTC.</summary>
    public const string SweepCron = "20 4 * * *";

    public static readonly JobDefinition<DeleteBlobs> DeleteBlobs =
        new("storage.delete_blobs", StorageJsonContext.Default.DeleteBlobs, new JobOptions());

    public static readonly JobDefinition<StorageProjectRef> ForgetProject =
        new("storage.forget_project", StorageJsonContext.Default.StorageProjectRef, new JobOptions());

    public static readonly JobDefinition<NoPayload> Sweep =
        new("storage.sweep", StorageJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });
}

/// <summary>Removes bytes whose rows are gone (spec 0041, AC-5, AC-13, AC-14; spec 0045 adds partial blobs).</summary>
internal sealed partial class DeleteBlobsJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IBlobStore blobs,
    TransformCache cache,
    StorageMetrics metrics,
    IBackupFence fence,
    ILogger<DeleteBlobsJob> logger) : IJobHandler<DeleteBlobs>
{
    public async Task HandleAsync(JobContext<DeleteBlobs> job, CancellationToken cancellationToken)
    {
        // Spec 0092, AC-5: no file bytes are deleted while a backup holds the fence; the job comes back in 5 minutes.
        var held = await fence.TryEnterSharedAsync(cancellationToken).ConfigureAwait(false) ?? throw new JobRetryException(BackupFenceWait.Retry);
        await using (held.ConfigureAwait(false))
        {
            await HandleHeldAsync(job, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleHeldAsync(JobContext<DeleteBlobs> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var payload = job.Payload;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            // Being deleted: storage.forget_project removes the project's whole folder.
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            if (payload.WholeBucket)
            {
                await blobs.DeletePrefixAsync(BucketPrefix.Of(payload.ProjectId, payload.BucketId), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                foreach (var blobId in payload.BlobIds)
                {
                    await blobs.DeleteAsync(new BlobKey(payload.ProjectId, payload.BucketId, blobId), cancellationToken).ConfigureAwait(false);
                }

                foreach (var uploadId in payload.UploadIds ?? [])
                {
                    await blobs.DeleteUploadAsync(new UploadKey(payload.ProjectId, payload.BucketId, UploadId.From(uploadId)), cancellationToken).ConfigureAwait(false);
                }

                metrics.BlobsDeleted(payload.BlobIds.Count + (payload.UploadIds?.Count ?? 0));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or BlobStoreUnavailableException)
        {
            // Spec 0047: an S3 failure is a BlobStoreUnavailableException whose inner exception holds only the status and code.
            LogDeleteFailed(logger, payload.ProjectId, payload.BucketId, exception);
            throw;
        }

        // Spec 0049, AC-11: the transform results of those blobs. A failure is logged inside and never retries the job.
        if (payload.WholeBucket)
        {
            cache.DeletePrefix(BucketPrefix.Of(payload.ProjectId, payload.BucketId));
        }
        else
        {
            foreach (var blobId in payload.BlobIds)
            {
                cache.DeleteBlob(new BlobKey(payload.ProjectId, payload.BucketId, blobId));
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete blobs of bucket {BucketId} in project {ProjectId}; the job retries")]
    private static partial void LogDeleteFailed(ILogger logger, ProjectId projectId, BucketId bucketId, Exception exception);
}

/// <summary>On <c>project.deleted</c>, queues <c>storage.forget_project</c> (spec 0041, AC-18).</summary>
internal sealed class StorageProjectsConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "storage_projects";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [ProjectDeleted.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            if (recorded.Event.Type != ProjectDeleted.Type)
            {
                continue;
            }

            var deleted = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.ProjectDeleted)
                ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no project.deleted payload.");
            await queue.EnqueueAsync(context.Connection, context.Transaction, StorageJobs.ForgetProject, new StorageProjectRef(deleted.ProjectId),
                new EnqueueOptions { DedupeKey = $"storage.forget_project:{deleted.ProjectId}", OrganizationId = deleted.OrganizationId, ProjectId = deleted.ProjectId },
                cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Deletes a deleted project's buckets, files and folder (spec 0041, AC-18).</summary>
internal sealed partial class ForgetProjectJob(NpgsqlDataSource database, IBlobStore blobs, TransformCache cache, IBackupFence fence, ILogger<ForgetProjectJob> logger)
    : IJobHandler<StorageProjectRef>
{
    /// <summary>The most rows one transaction deletes.</summary>
    public const int BatchSize = 10_000;

    private const string DeleteFiles = "DELETE FROM storage.files WHERE id IN (SELECT id FROM storage.files WHERE project_id = $1 LIMIT $2)";

    private const string DeleteUploads = "DELETE FROM storage.uploads WHERE id IN (SELECT id FROM storage.uploads WHERE project_id = $1 LIMIT $2)";

    private const string DeleteBuckets = "DELETE FROM storage.buckets WHERE id IN (SELECT id FROM storage.buckets WHERE project_id = $1 LIMIT $2)";

    public async Task HandleAsync(JobContext<StorageProjectRef> job, CancellationToken cancellationToken)
    {
        // Spec 0092, AC-5: no file bytes are deleted while a backup holds the fence; the job comes back in 5 minutes.
        var held = await fence.TryEnterSharedAsync(cancellationToken).ConfigureAwait(false) ?? throw new JobRetryException(BackupFenceWait.Retry);
        await using (held.ConfigureAwait(false))
        {
            await HandleHeldAsync(job, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleHeldAsync(JobContext<StorageProjectRef> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var projectId = job.Payload.ProjectId;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Small transactions, so a project with millions of files never holds one long delete. A stop at any point leaves
        // rows the next run deletes, and the folder goes last, when no row names a file in it. The uploads' bytes leave
        // with the folder too (spec 0045, AC-18).
        var files = await DeleteAllAsync(connection, projectId, DeleteFiles, cancellationToken).ConfigureAwait(false);
        await DeleteAllAsync(connection, projectId, DeleteUploads, cancellationToken).ConfigureAwait(false);
        var buckets = await DeleteAllAsync(connection, projectId, DeleteBuckets, cancellationToken).ConfigureAwait(false);
        await blobs.DeletePrefixAsync(BucketPrefix.Of(projectId), cancellationToken).ConfigureAwait(false);
        cache.DeletePrefix(BucketPrefix.Of(projectId));
        LogForgot(logger, projectId, buckets, files);
    }

    private static async Task<long> DeleteAllAsync(NpgsqlConnection connection, ProjectId projectId, string batch, CancellationToken cancellationToken)
    {
        var total = 0L;
        int deleted;
        do
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await StorageSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            await using (var delete = new NpgsqlCommand(batch, connection, transaction))
            {
                delete.Parameters.Add(new NpgsqlParameter { Value = projectId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
                delete.Parameters.Add(new NpgsqlParameter { Value = BatchSize, NpgsqlDbType = NpgsqlDbType.Integer });
                deleted = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            total += deleted;
        }
        while (deleted == BatchSize);

        return total;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Forgot project {ProjectId}: {Buckets} buckets and {Files} files")]
    private static partial void LogForgot(ILogger logger, ProjectId projectId, long buckets, long files);
}

/// <summary>
/// The daily sweep (spec 0041, AC-15): per project folder, blobs older than an hour that no file row names; staged
/// writes older than a day; and the folders of projects that no longer exist.
/// </summary>
internal sealed partial class SweepJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IBlobStore blobs,
    TransformCache cache,
    StorageMetrics metrics,
    TimeProvider time,
    IBackupFence fence,
    ILogger<SweepJob> logger) : IJobHandler<NoPayload>
{
    public static readonly TimeSpan OrphanAge = TimeSpan.FromHours(1);

    public static readonly TimeSpan StagedAge = TimeSpan.FromDays(1);

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        // Spec 0092, AC-5: no file bytes are deleted while a backup holds the fence; the job comes back in 5 minutes.
        var held = await fence.TryEnterSharedAsync(cancellationToken).ConfigureAwait(false) ?? throw new JobRetryException(BackupFenceWait.Retry);
        await using (held.ConfigureAwait(false))
        {
            await HandleHeldAsync(job, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleHeldAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var orphans = 0;
        var folders = 0;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await foreach (var folder in blobs.ListProjectsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!ProjectId.TryParse(folder.Path["projects/".Length..], null, out var projectId))
            {
                continue;
            }

            if (await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false) is null)
            {
                await blobs.DeletePrefixAsync(folder, cancellationToken).ConfigureAwait(false);
                folders++;
                continue;
            }

            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            await StorageSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            var known = await KnownBlobsAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);

            await foreach (var (key, writtenAt) in blobs.ListAsync(folder, cancellationToken).ConfigureAwait(false))
            {
                if (!known.Contains(key.BlobId) && writtenAt < now - OrphanAge)
                {
                    await blobs.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
                    orphans++;
                }
            }

            // Spec 0045, AC-10: partial blobs older than a day that no upload row names (a crash between a delete and its blob).
            var uploads = new HashSet<Guid>();
            await using (var select = new NpgsqlCommand("SELECT id FROM storage.uploads WHERE project_id = $1", connection, transaction))
            {
                select.Parameters.Add(new NpgsqlParameter { Value = projectId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    uploads.Add(reader.GetGuid(0));
                }
            }

            await foreach (var (key, writtenAt) in blobs.ListUploadsAsync(folder, cancellationToken).ConfigureAwait(false))
            {
                if (!uploads.Contains(key.UploadId.Value) && writtenAt < now - StagedAge)
                {
                    await blobs.DeleteUploadAsync(key, cancellationToken).ConfigureAwait(false);
                    orphans++;
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var staged = await blobs.DeleteStaleStagedAsync(now - StagedAge, cancellationToken).ConfigureAwait(false);
        var cached = await SweepCacheAsync(connection, now, cancellationToken).ConfigureAwait(false);
        metrics.SweepRemoved(orphans + staged + folders);
        LogSwept(logger, orphans, staged, folders, cached);
    }

    // Spec 0049, AC-11: cache folders of projects that no longer exist, blob folders no file row names (a transform that
    // finished after its delete job), and temporary results, each older than an hour.
    private async Task<int> SweepCacheAsync(NpgsqlConnection connection, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var removed = 0;
        try
        {
            foreach (var projectId in cache.ListProjects().ToList())
            {
                if (await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false) is null)
                {
                    cache.DeletePrefix(BucketPrefix.Of(projectId));
                    removed++;
                    continue;
                }

                HashSet<Guid> known;
                await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
                {
                    await StorageSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
                    known = await KnownBlobsAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                }

                foreach (var (key, writtenAt) in cache.ListBlobs(projectId).ToList())
                {
                    if (!known.Contains(key.BlobId) && writtenAt < now - OrphanAge)
                    {
                        cache.DeleteBlob(key);
                        removed++;
                    }
                }
            }

            removed += cache.DeleteStaleTemp(now - OrphanAge);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogCacheSweepFailed(logger, exception);
        }

        return removed;
    }

    private static async Task<HashSet<Guid>> KnownBlobsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        var known = new HashSet<Guid>();
        await using var select = new NpgsqlCommand("SELECT blob_id FROM storage.files WHERE project_id = $1", connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = projectId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            known.Add(reader.GetGuid(0));
        }

        return known;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The storage sweep could not finish its pass over the image transform cache")]
    private static partial void LogCacheSweepFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Storage sweep removed {Orphans} orphan blobs, {Staged} stale staged writes, {Folders} folders of deleted projects and {Cached} transform cache entries")]
    private static partial void LogSwept(ILogger logger, int orphans, int staged, int folders, int cached);
}

/// <summary>How long a delete job waits when a backup holds the fence (spec 0092, AC-5).</summary>
internal static class BackupFenceWait
{
    public static readonly TimeSpan Retry = TimeSpan.FromMinutes(5);
}
