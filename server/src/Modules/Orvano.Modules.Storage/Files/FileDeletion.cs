using Npgsql;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Storage.Blobs;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Cleanup;
using Orvano.Modules.Storage.Persistence;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Files;

/// <summary>
/// The one way a file row goes (spec 0041, AC-14), shared by <c>file.delete</c> and the row files job (spec 0051, AC-10):
/// the row is removed, its blob is queued on <c>storage.delete_blobs</c>, and <c>storage.file.deleted</c> is written with
/// its audit row, all in the caller's open transaction. The caller has already checked the rules.
/// </summary>
internal static class FileDeletion
{
    internal sealed record Writers(IOutboxWriter Outbox, IAuditWriter Audit, IJobQueue Queue);

    public static async Task DeleteAsync(StorageDbContext db, NpgsqlConnection connection, NpgsqlTransaction transaction, Writers writers,
        OrganizationId? organization, ProjectId projectId, BucketRecord bucket, FileRecord file, DateTimeOffset now, bool anonymous,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(writers);
        ArgumentNullException.ThrowIfNull(bucket);
        ArgumentNullException.ThrowIfNull(file);
        var body = StoredFile.From(file, bucket);
        var fields = file.Fields();
        db.Files.Remove(file);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var key = new BlobKey(projectId, bucket.Id, file.BlobId);
        await writers.Queue.EnqueueAsync(connection, transaction, StorageJobs.DeleteBlobs, DeleteBlobs.Of(key.ProjectId, key.BucketId, key.BlobId),
            new EnqueueOptions { DedupeKey = $"storage.delete_blobs:{key.BlobId:N}", OrganizationId = organization, ProjectId = key.ProjectId },
            cancellationToken).ConfigureAwait(false);
        await writers.Outbox.WriteManyAsync(connection, transaction, StoredFileDeleted.Definition, organization, projectId,
            [(bucket.Name, new StoredFileDeleted(body.ToEvent()))], now, anonymous, cancellationToken).ConfigureAwait(false);
        await writers.Audit.WriteAsync(connection, transaction, new AuditEntry(StoredFileDeleted.Type, "file", file.Id.ToString(),
            AuditDiff.Of(fields, null), organization, projectId, now, anonymous), cancellationToken).ConfigureAwait(false);
    }
}
