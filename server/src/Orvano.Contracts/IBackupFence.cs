namespace Orvano.Contracts;

/// <summary>
/// The backup fence (spec 0092, AC-5): the Postgres advisory lock <c>orvano.backups.files</c>. A backup holds it
/// exclusively from before its database dump starts until its last file archive is written, so the dump and the archives
/// agree. A job that deletes file bytes under a backed up folder (uploads, function sources, site files) takes it shared
/// around its delete step and, when a backup holds it, retries later instead of deleting.
/// </summary>
public interface IBackupFence
{
    /// <summary>
    /// Takes the fence shared on a connection of its own, without waiting. Answers a handle that releases it when disposed,
    /// or <see langword="null"/> when a backup holds it (retry the delete in 5 minutes).
    /// </summary>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    Task<IAsyncDisposable?> TryEnterSharedAsync(CancellationToken cancellationToken);

    /// <summary>How long a delete waits before it tries again when a backup holds the fence.</summary>
    static TimeSpan RetryDelay => TimeSpan.FromMinutes(5);
}
