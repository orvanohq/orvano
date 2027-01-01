using Orvano.Modules.Backups.Engine;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Backups.Targets;

/// <summary>
/// Where backups are written (spec 0092, AC-4): a folder per backup, or a prefix per backup in a bucket. A backup is
/// complete only when its <c>manifest.json</c> exists, which is always written last. Every delete is idempotent. No call
/// here runs inside an open database transaction.
/// </summary>
internal interface IBackupTarget
{
    /// <summary><c>local</c> or <c>s3</c>.</summary>
    string Name { get; }

    /// <summary>Starts writing a new backup's files.</summary>
    Task<IBackupWriter> BeginAsync(BackupId id, CancellationToken cancellationToken);

    /// <summary>The manifest's bytes of a complete backup, or <see langword="null"/> when there is none.</summary>
    Task<byte[]?> ReadManifestAsync(BackupId id, CancellationToken cancellationToken);

    /// <summary>Opens one of a backup's files for reading.</summary>
    Task<Stream> OpenReadAsync(BackupId id, string fileName, CancellationToken cancellationToken);

    /// <summary>The IDs of every backup folder or prefix, complete or not, with when it was last written.</summary>
    Task<IReadOnlyList<(BackupId Id, DateTimeOffset LastWrite, bool Complete)>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Deletes a backup's files: the manifest first, so it is never seen half deleted as complete. A missing one is success.</summary>
    Task DeleteAsync(BackupId id, CancellationToken cancellationToken);

    /// <summary>Removes leftovers of crashed writes older than <paramref name="before"/> (S3 multipart uploads); none on a folder.</summary>
    Task CleanLeftoversAsync(DateTimeOffset before, CancellationToken cancellationToken);
}

/// <summary>Writes one backup's files, then its manifest; or aborts and removes everything it wrote.</summary>
internal interface IBackupWriter : IAsyncDisposable
{
    /// <summary>
    /// Starts one file of about <paramref name="expected"/> bytes (an estimate; the file may end up smaller or larger).
    /// Write into its stream, then complete it before the next file starts.
    /// </summary>
    Task<ITargetFile> CreateFileAsync(string fileName, long expected, CancellationToken cancellationToken);

    /// <summary>Writes the manifest, the last object of a backup.</summary>
    Task WriteManifestAsync(byte[] manifest, CancellationToken cancellationToken);

    /// <summary>Removes every file written so far and any open upload. Safe to call more than once.</summary>
    Task AbortAsync(CancellationToken cancellationToken);
}

/// <summary>One file being written.</summary>
internal interface ITargetFile : IAsyncDisposable
{
    /// <summary>Where the file's bytes go.</summary>
    Stream Stream { get; }

    /// <summary>Makes the file durable under its name.</summary>
    Task CompleteAsync(CancellationToken cancellationToken);
}

/// <summary>A target could not be read or written (<see cref="Reason"/> is <c>target_unavailable</c>, <c>target_unwritable</c> or <c>out_of_space</c>).</summary>
internal sealed class BackupTargetException(string reason, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Reason { get; } = reason;
}

/// <summary>Reads backups on a target and checks them.</summary>
internal static class BackupTargetReads
{
    /// <summary>Every complete backup's manifest on the target, newest first; a manifest that does not parse is left out.</summary>
    public static async Task<List<BackupManifest>> ManifestsAsync(IBackupTarget target, CancellationToken cancellationToken)
    {
        var manifests = new List<BackupManifest>();
        foreach (var (id, _, complete) in await target.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!complete)
            {
                continue;
            }

            var bytes = await target.ReadManifestAsync(id, cancellationToken).ConfigureAwait(false);
            if (bytes is not null && BackupManifest.TryParse(bytes) is { } manifest && manifest.Id == id)
            {
                manifests.Add(manifest);
            }
        }

        return [.. manifests.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id.Value)];
    }
}
