using Microsoft.EntityFrameworkCore;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Storage.Access;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Files;

/// <summary>How a lookup locks what it finds.</summary>
internal enum FileLock
{
    /// <summary>No lock: a read.</summary>
    None,

    /// <summary>The bucket <c>FOR SHARE</c> and the file <c>FOR UPDATE</c>: a change to the file.</summary>
    ForUpdate,
}

/// <summary>
/// Finds a bucket and one of its files in the open transaction's project, for a caller (spec 0041, AC-6 and AC-12): a
/// bucket the caller may not see answers <c>storage.bucket_not_found</c>; an unknown or malformed file ID, or a file of
/// another bucket, answers <c>storage.file_not_found</c>.
/// </summary>
internal static class FileLookup
{
    internal sealed record Found(BucketRecord? Bucket, FileRecord? File, ProblemResult? Problem);

    public static async Task<Found> FindAsync(StorageDbContext db, PermissionCaller caller, string bucketName, string fileId, FileLock mode,
        CancellationToken cancellationToken)
    {
        var bucket = await BucketEndpoints.FindAsync(db, bucketName, tracked: false, cancellationToken, forShare: mode == FileLock.ForUpdate)
            .ConfigureAwait(false);
        if (bucket is null || !StorageAccess.CanSee(caller, bucket))
        {
            return new Found(null, null, BucketEndpoints.NotFound(bucketName));
        }

        if (!FileId.TryParse(fileId, null, out var id))
        {
            return new Found(bucket, null, FileNotFound(fileId));
        }

        var file = await FindFileAsync(db, bucket.Id, id, mode == FileLock.ForUpdate, cancellationToken).ConfigureAwait(false);
        return file is null ? new Found(bucket, null, FileNotFound(fileId)) : new Found(bucket, file, null);
    }

    /// <summary>One file of a bucket, tracked so a change can save it; locked <c>FOR UPDATE</c> when asked.</summary>
    public static Task<FileRecord?> FindFileAsync(StorageDbContext db, BucketId bucketId, FileId fileId, bool forUpdate, CancellationToken cancellationToken)
    {
        var (bucket, file) = (bucketId.Value, fileId.Value);
        var query = forUpdate
            ? db.Files.FromSql($"SELECT * FROM storage.files WHERE id = {file} AND bucket_id = {bucket} FOR UPDATE")
            : db.Files.FromSql($"SELECT * FROM storage.files WHERE id = {file} AND bucket_id = {bucket}").AsNoTracking();
        return query.FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>A file action the caller may see but not take (spec 0043, AC-5): <c>403</c> <c>storage.permission_denied</c>.</summary>
    public static ProblemResult Denied(string detail) => StorageErrors.PermissionDenied.Problem(detail);

    public static ProblemResult FileNotFound(string fileId) =>
        StorageErrors.FileNotFound.Problem($"The bucket has no file with the ID '{fileId}'.");
}
