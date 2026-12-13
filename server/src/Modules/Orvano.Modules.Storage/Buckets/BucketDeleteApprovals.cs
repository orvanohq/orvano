using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Modules.Storage.Persistence;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Buckets;

/// <summary>What an agent's bucket delete request hands the approval queue (spec 0067, AC-11), from the bucket as read now.</summary>
internal static class BucketDeleteRequests
{
    public static ApprovalRequest RequestFor(BucketRecord bucket, long files, long bytes, string? reason, ApprovalAgent agent, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(bucket);
        ArgumentNullException.ThrowIfNull(agent);
        List<string> warnings = [];
        if (files > 0)
        {
            warnings.Add("Links to its files stop working.");
        }

        if (bucket.Public)
        {
            warnings.Add("It is public.");
        }

        var lines = new[]
        {
            $"Delete bucket {bucket.Name} ({bucket.Id})",
            string.Create(CultureInfo.InvariantCulture, $"Its {files} {(files == 1 ? "file" : "files")} ({SizeText(bytes)}) are removed for good."),
        };
        var preview = new ApprovalPreview(lines, Destructive: true, ChangesRules: false, [$"bucket {bucket.Name}"], warnings);
        return new ApprovalRequest(ApprovalKinds.BucketDelete, bucket.Id.Value, bucket.Id.ToString(), $"Delete bucket {bucket.Name}", reason, preview,
            BucketDeletion.Digest(bucket.Id, bucket.Name, files, bytes), now + ApprovalLifetimes.Delete, agent);
    }

    /// <summary>A byte count for people: B, KB, MB, GB or TB with one decimal (1,000 based).</summary>
    public static string SizeText(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1000;
            unit++;
        }

        return unit == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes} B")
            : string.Create(CultureInfo.InvariantCulture, $"{value:0.0} {units[unit]}");
    }
}

/// <summary>
/// The <c>bucket_delete</c> kind of approval (spec 0067, AC-12, AC-13): the check reads the bucket on the app login without
/// locks (a gone bucket is runnable: its own delete event settles the approval); the run locks it by ID and deletes it
/// through <see cref="BucketDeletion"/> as the approving person, when its parts still hash to the digest.
/// </summary>
internal sealed class BucketDeleteApprovalTarget(NpgsqlDataSource database, StorageDbContext db, BucketDeletion deletion) : IApprovalTarget
{
    public string Kind => ApprovalKinds.BucketDelete;

    public string RequiredScope => ApiScopes.StorageWrite;

    public async Task<ApprovalTargetCheck> CheckAsync(ProjectId projectId, Guid targetId, byte[] digest, ApprovalId approvalId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(digest);
        var bucketId = BucketId.From(targetId);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await StorageSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        string? name;
        await using (var read = new NpgsqlCommand("SELECT name FROM storage.buckets WHERE id = $1", connection, transaction))
        {
            read.Parameters.Add(new NpgsqlParameter { Value = targetId, NpgsqlDbType = NpgsqlDbType.Uuid });
            name = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }

        if (name is null)
        {
            return ApprovalTargetCheck.Runnable;
        }

        var (files, bytes) = await BucketDeletion.CountAsync(connection, transaction, bucketId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ApprovalDigests.Matches(BucketDeletion.Digest(bucketId, name, files, bytes), digest)
            ? ApprovalTargetCheck.Runnable
            : Changed(name);
    }

    public async Task<ApprovalRunResult> RunAsync(ApprovalRun run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        var bucketId = BucketId.From(run.TargetId);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = StorageSql.Raw(db, transaction);
        var bucket = await BucketDeletion.FindByIdAsync(db, bucketId, cancellationToken).ConfigureAwait(false);
        if (bucket is null)
        {
            // Its own delete event settles this approval (AC-13): a retry after this approval's own delete heals it.
            return ApprovalRunResult.Refused(StorageErrors.BucketNotFound, $"The bucket {bucketId} no longer exists.");
        }

        var (files, bytes) = await BucketDeletion.CountAsync(connection, raw, bucket.Id, cancellationToken).ConfigureAwait(false);
        if (!ApprovalDigests.Matches(BucketDeletion.Digest(bucket.Id, bucket.Name, files, bytes), run.Digest))
        {
            var changed = Changed(bucket.Name);
            return ApprovalRunResult.Void(changed.VoidReason!, changed.Detail!);
        }

        await deletion.DeleteAsync(connection, raw, bucket, run.ApprovalId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ApprovalRunResult.Done;
    }

    private static ApprovalTargetCheck Changed(string name) =>
        new(ApprovalVoidReasons.TargetChanged, $"The bucket {name} gained or lost files since the delete was asked for.");
}
