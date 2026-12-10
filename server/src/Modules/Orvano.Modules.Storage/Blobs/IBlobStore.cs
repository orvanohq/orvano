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

    /// <summary>
    /// Appends to an upload's partial blob (spec 0045, AC-15): cuts it back to <paramref name="fromOffset"/> (bytes written
    /// but never recorded are dropped), then copies <paramref name="source"/> after it, at most <paramref name="maxBytes"/>
    /// bytes, and flushes to disk. A blob that does not exist is created when <paramref name="fromOffset"/> is 0. Reading
    /// the source stops at <paramref name="cancellationToken"/> or a failed read, and what was written so far is flushed and
    /// answered; writes never stop halfway. A write that fails cuts the blob back to <paramref name="fromOffset"/> and throws
    /// <see cref="BlobStoreUnavailableException"/>.
    /// </summary>
    Task<AppendResult> AppendAsync(UploadKey key, long fromOffset, Stream source, long maxBytes, CancellationToken cancellationToken);

    /// <summary>The first <paramref name="count"/> bytes of an upload's partial blob (fewer when it is shorter).</summary>
    Task<byte[]> ReadHeadAsync(UploadKey key, int count, CancellationToken cancellationToken);

    /// <summary>
    /// Reads a whole partial blob once (spec 0045, AC-8): its size, SHA-256 and first bytes, or <see langword="null"/>
    /// when it is missing.
    /// </summary>
    Task<BlobDigest?> HashAsync(UploadKey key, CancellationToken cancellationToken);

    /// <summary>Moves a finished upload's partial blob to a file's blob key. Never overwrites.</summary>
    Task CommitUploadAsync(UploadKey upload, BlobKey file, CancellationToken cancellationToken);

    /// <summary>Moves a file blob back to its upload when the finish's transaction failed. Never overwrites.</summary>
    Task UncommitUploadAsync(BlobKey file, UploadKey upload, CancellationToken cancellationToken);

    /// <summary>Deletes an upload's partial blob; a missing one is not an error.</summary>
    Task DeleteUploadAsync(UploadKey key, CancellationToken cancellationToken);

    /// <summary>The partial blobs under a project folder, with when each was last written (for the sweep).</summary>
    IAsyncEnumerable<(UploadKey Key, DateTimeOffset WrittenAt)> ListUploadsAsync(BucketPrefix project, CancellationToken cancellationToken);
}

/// <summary>How an append ended (spec 0045, AC-7 and AC-12).</summary>
internal enum AppendEnd
{
    /// <summary>The source ended normally, within the limit.</summary>
    Completed,

    /// <summary>The source held more than the limit; the blob was cut back to where the append started.</summary>
    OverLimit,

    /// <summary>Reading the source stopped early (the client went away, the request was aborted, the lease was lost).</summary>
    Interrupted,

    /// <summary>The partial blob is shorter than where the append was told to start (or missing); nothing was written.</summary>
    Missing,
}

/// <summary>An append's outcome: the bytes written after the start offset, flushed to disk, and how it ended.</summary>
internal sealed record AppendResult(long Written, AppendEnd End);

/// <summary>A blob read whole: its size, SHA-256 and first bytes (for the sniffer).</summary>
internal sealed record BlobDigest(long Size, byte[] Sha256, byte[] Head);

/// <summary>A staged write: its size, SHA-256 and first bytes (for the sniffer), and the store's own handle.</summary>
internal sealed record StagedBlob(string Handle, long Size, byte[] Sha256, byte[] Head);

/// <summary>A streamed body passed its size limit.</summary>
internal sealed class BlobTooLargeException(long limit) : Exception($"The body passed the limit of {limit} bytes.")
{
    public long Limit { get; } = limit;
}

/// <summary>The blob store could not do its work (disk full, read only, gone): answered as <c>storage.unavailable</c>.</summary>
internal sealed class BlobStoreUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
