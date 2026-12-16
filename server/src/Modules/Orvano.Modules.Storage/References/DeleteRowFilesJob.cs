using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Orvano.Contracts;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Storage.Access;
using Orvano.Modules.Storage.Cleanup;
using Orvano.Modules.Storage.Files;
using Orvano.Modules.Storage.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.References;

/// <summary>One file of a deleted row: the column's bucket name and the file.</summary>
internal sealed record DeleteRowFile(string Bucket, FileId FileId);

/// <summary>
/// The payload of <c>storage.delete_row_files</c> (spec 0051, AC-9): the deleted row, its files and the caller's facts
/// as the delete had them; spec 0094 adds the row's database by name, for the record only.
/// </summary>
internal sealed record DeleteRowFiles(
    ProjectId ProjectId,
    string Table,
    Guid RowId,
    IReadOnlyList<DeleteRowFile> Files,
    string CallerKind,
    UserId? UserId,
    IReadOnlyList<string> Labels,
    bool Bypass,
    string? Database = null)
{
    public static DeleteRowFiles From(RowFilesDeletion deletion)
    {
        ArgumentNullException.ThrowIfNull(deletion);
        var caller = deletion.Caller;
        return new DeleteRowFiles(deletion.ProjectId, deletion.Table, deletion.RowId,
            [.. deletion.Files.Distinct().Select(f => new DeleteRowFile(f.Bucket, f.FileId))],
            caller.Kind.ToString().ToLowerInvariant(), caller.UserId, [.. caller.Labels], caller.Bypass, deletion.Database);
    }

    public RulesCaller Caller() => new(
        Enum.TryParse<RulesCallerKind>(CallerKind, ignoreCase: true, out var kind) && Enum.IsDefined(kind)
            ? kind
            : throw new PermanentJobException($"The stored caller kind '{CallerKind}' is not known."),
        UserId, Labels, Bypass);
}

/// <summary>
/// Deletes a deleted row's files under the bucket's rules (spec 0051, AC-10): one transaction, the project held, the
/// buckets locked <c>FOR SHARE</c> in name order and the files <c>FOR UPDATE</c> in ID order, each file deleted only when
/// it still exists in that bucket and the stored caller may delete it now; every other file is kept. Runs as
/// <c>system</c>; a failure rolls everything back, and a rerun skips files already gone.
/// </summary>
internal sealed partial class DeleteRowFilesJob(
    StorageDbContext db,
    IProjectDirectory projects,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IJobQueue queue,
    StorageMetrics metrics,
    TimeProvider time,
    ILogger<DeleteRowFilesJob> logger) : IJobHandler<DeleteRowFiles>
{
    public static readonly JobDefinition<DeleteRowFiles> Definition =
        new("storage.delete_row_files", StorageJsonContext.Default.DeleteRowFiles, new JobOptions());

    public async Task HandleAsync(JobContext<DeleteRowFiles> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var payload = job.Payload;
        var project = await projects.FindAsync(payload.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return;
        }

        var caller = PermissionCaller.From(payload.Caller());
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = StorageSql.Raw(db, transaction);
        if (!await projects.HoldAsync(connection, raw, payload.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            // Gone or being deleted: storage.forget_project removes every file.
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await StorageSql.UseProjectAsync(connection, raw, payload.ProjectId, cancellationToken).ConfigureAwait(false);
        var names = payload.Files.Select(f => f.Bucket).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var buckets = await db.Buckets.FromSql($"SELECT * FROM storage.buckets WHERE name = ANY({names}) ORDER BY name FOR SHARE")
            .AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var bucketsByName = buckets.ToDictionary(b => b.Name, StringComparer.Ordinal);
        var ids = payload.Files.Select(f => f.FileId.Value).Distinct().Order().ToArray();
        var files = await db.Files.FromSql($"SELECT * FROM storage.files WHERE id = ANY({ids}) ORDER BY id FOR UPDATE")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var filesById = files.ToDictionary(f => f.Id);

        var writers = new FileDeletion.Writers(outbox, audit, queue);
        var (deleted, kept) = (0, 0);
        foreach (var named in payload.Files.DistinctBy(f => f.FileId).OrderBy(f => f.FileId.Value))
        {
            if (!filesById.TryGetValue(named.FileId, out var file) || !bucketsByName.TryGetValue(named.Bucket, out var bucket) || file.BucketId != bucket.Id)
            {
                continue;
            }

            if (!caller.Bypass && !(StorageAccess.CanSee(caller, bucket) && StorageAccess.CanDelete(caller, bucket, file.OwnerId?.Value)))
            {
                kept++;
                continue;
            }

            await FileDeletion.DeleteAsync(db, connection, raw, writers, project.OrganizationId, payload.ProjectId, bucket, file, now, anonymous: false,
                cancellationToken).ConfigureAwait(false);
            deleted++;
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        metrics.RowFilesDeleted("deleted", deleted);
        metrics.RowFilesDeleted("kept", kept);
        LogDone(logger, payload.ProjectId, deleted, kept);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Row files of project {ProjectId}: {Deleted} deleted, {Kept} kept.")]
    private static partial void LogDone(ILogger logger, ProjectId projectId, int deleted, int kept);
}
