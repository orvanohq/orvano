namespace Orvano.Modules.Storage.Blobs;

/// <summary>
/// Where file bytes live (spec 0041): local disk in this feature, S3 by <c>Storage:Backend</c> in feature 45. A write
/// is staged first (counted, hashed and size checked while it streams), then committed under its key or discarded, so
/// a refused upload never lands next to real files.
/// </summary>
internal interface IBlobStore
{
    /// <summary>
    /// Copies <paramref name="source"/> into a staged blob, counting and hashing as it goes. Throws
    /// <see cref="BlobTooLargeException"/> (after removing what it wrote) at the first byte past <paramref name="limit"/>.
    /// </summary>
    Task<StagedBlob> StageAsync(Stream source, long limit, CancellationToken cancellationToken);

    /// <summary>Moves a staged blob to its key. Never overwrites: a key is new for every write.</summary>
    Task CommitAsync(StagedBlob staged, BlobKey key, CancellationToken cancellationToken);

    /// <summary>Removes a staged blob that will not be committed. Never throws for one already gone.</summary>
    Task DiscardAsync(StagedBlob staged);

    /// <summary>Opens a blob for reading (seekable, shared with deletes), or <see langword="null"/> when its bytes are missing.</summary>
    Task<Stream?> OpenReadAsync(BlobKey key, CancellationToken cancellationToken);

    /// <summary>Deletes one blob; a missing one is not an error.</summary>
    Task DeleteAsync(BlobKey key, CancellationToken cancellationToken);

    /// <summary>Deletes every blob under a project or bucket folder, and the folder.</summary>
    Task DeletePrefixAsync(BucketPrefix prefix, CancellationToken cancellationToken);

    /// <summary>The project folders that exist (for the sweep).</summary>
    IAsyncEnumerable<BucketPrefix> ListProjectsAsync(CancellationToken cancellationToken);

    /// <summary>The blobs under a project folder, with when each was last written (for the sweep).</summary>
    IAsyncEnumerable<(BlobKey Key, DateTimeOffset WrittenAt)> ListAsync(BucketPrefix project, CancellationToken cancellationToken);

    /// <summary>Removes staged blobs older than <paramref name="cutoff"/> and answers how many.</summary>
    Task<int> DeleteStaleStagedAsync(DateTimeOffset cutoff, CancellationToken cancellationToken);
}

/// <summary>A staged write: its size, SHA-256 and first bytes (for the sniffer), and the store's own handle.</summary>
internal sealed record StagedBlob(string Handle, long Size, byte[] Sha256, byte[] Head);

/// <summary>A streamed body passed its size limit.</summary>
internal sealed class BlobTooLargeException(long limit) : Exception($"The body passed the limit of {limit} bytes.")
{
    public long Limit { get; } = limit;
}

/// <summary>The blob store could not do its work (disk full, read only, gone): answered as <c>storage.unavailable</c>.</summary>
internal sealed class BlobStoreUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
