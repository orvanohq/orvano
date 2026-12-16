using System.Data.Common;
using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// What the Database module asks Storage about the files a <c>file</c> column names (spec 0051). Implemented by the
/// Storage module, which decides every answer with its own access check on the bucket's stored rules; the caller never
/// reads Storage's tables. Every read runs in Storage's own short transaction under the project wall.
/// </summary>
public interface IFileReferences
{
    /// <summary>Which of the named buckets exist in the project.</summary>
    /// <param name="projectId">The project.</param>
    /// <param name="names">Bucket names.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlySet<string>> FindBucketsAsync(ProjectId projectId, IReadOnlyCollection<string> names, CancellationToken cancellationToken);

    /// <summary>
    /// Which of the files exist in the project's bucket and may be read by the caller (any existing one for a caller
    /// that bypasses rules). A missing file, a hidden file and a file of another bucket or project are all left out.
    /// </summary>
    /// <param name="projectId">The project.</param>
    /// <param name="caller">The caller writing the row.</param>
    /// <param name="bucket">The column's bucket name.</param>
    /// <param name="files">The file IDs the write sends.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlySet<FileId>> FindReadableAsync(ProjectId projectId, RulesCaller caller, string bucket, IReadOnlyCollection<FileId> files,
        CancellationToken cancellationToken);

    /// <summary>
    /// A link for each file, for the caller reading a row: a public bucket's plain URL, a signed link when the caller may
    /// read the file, else no URL (a missing file answers the same). Every asked ID has an entry; when Storage cannot
    /// answer, every entry has no URL (spec 0051, AC-8).
    /// </summary>
    /// <param name="projectId">The project.</param>
    /// <param name="caller">The caller reading the row.</param>
    /// <param name="bucket">The column's bucket name; null for a column made before spec 0051, whose files resolve nowhere.</param>
    /// <param name="files">The file IDs the answer holds.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyDictionary<FileId, FileLink>> LinkAsync(ProjectId projectId, RulesCaller caller, string? bucket, IReadOnlyCollection<FileId> files,
        CancellationToken cancellationToken);

    /// <summary>
    /// Queues the deletion of a deleted row's files in the caller's open transaction (the job queue only, run as the app
    /// login), so it runs only if the row delete commits. The job decides each file again when it runs.
    /// </summary>
    /// <param name="connection">The caller's open Npgsql connection.</param>
    /// <param name="transaction">The caller's open Npgsql transaction on that connection.</param>
    /// <param name="deletion">The row and its files.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task QueueDeleteAsync(DbConnection connection, DbTransaction transaction, RowFilesDeletion deletion, CancellationToken cancellationToken);
}

/// <summary>A file column value's link (spec 0051, AC-5).</summary>
/// <param name="Id">The file the column names.</param>
/// <param name="Url">The URL to use, or null when the file is missing or the caller may not read it.</param>
/// <param name="ExpiresAt">When a signed URL stops working; null for a plain URL or no URL.</param>
public sealed record FileLink(FileId Id, string? Url, DateTimeOffset? ExpiresAt);

/// <summary>One file a deleted row names.</summary>
/// <param name="Bucket">The column's bucket name.</param>
/// <param name="FileId">The file.</param>
public sealed record RowFile(string Bucket, FileId FileId);

/// <summary>The files to delete because a row was deleted (spec 0051, AC-9).</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="Table">The row's table.</param>
/// <param name="RowId">The deleted row.</param>
/// <param name="Files">The distinct files of the row's <c>on_row_delete: delete</c> columns.</param>
/// <param name="Caller">The caller that deleted the row; the job decides with it.</param>
/// <param name="Database">The row's database by name (spec 0094, AC-19), for the job's record only: files are deleted by ID.</param>
public sealed record RowFilesDeletion(ProjectId ProjectId, string Table, Guid RowId, IReadOnlyList<RowFile> Files, RulesCaller Caller, string Database);
