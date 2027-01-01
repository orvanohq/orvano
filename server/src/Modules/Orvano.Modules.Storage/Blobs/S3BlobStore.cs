using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;

namespace Orvano.Modules.Storage.Blobs;

/// <summary>
/// The blob store on an S3 compatible bucket (spec 0047). Staged writes and unfinished resumable uploads stay in the
/// local work folder (<see cref="LocalBlobStore"/> over <c>Storage:RootPath</c>), where they are counted, hashed and
/// sniffed; a commit sends exactly those bytes under the same key as on disk, with a checksum the store verifies
/// (<c>x-amz-checksum-sha256</c>, or <c>Content-MD5</c>, on a single <c>PUT</c> up to 100 MiB; <c>Content-MD5</c> on
/// every part above). Every key comes from <see cref="BlobKey"/>, <see cref="UploadKey"/> or <see cref="BucketPrefix"/>
/// and is checked against its grammar first; every call goes through <see cref="S3Client.CallAsync{T}"/>.
/// </summary>
internal sealed partial class S3BlobStore(LocalBlobStore local, S3Client s3, ILogger<S3BlobStore> logger) : IBlobStore
{
    /// <summary>The largest object sent as one <c>PUT</c> (100 MiB); larger ones go as a multipart upload. Tests make it small.</summary>
    public long SinglePutLimit { get; set; } = 100 * StorageOptions.MiB;

    /// <summary>The smallest multipart part (64 MiB, above S3's 5 MiB floor, so a 5 GiB file is 80 parts). Tests make it small.</summary>
    public long MinPartSize { get; set; } = 64 * StorageOptions.MiB;

    /// <summary>S3's limit on parts in one multipart upload.</summary>
    public const int MaxParts = 10_000;

    /// <summary>The store marker's key, at the bucket root (spec 0047, AC-9).</summary>
    public const string MarkerKey = "orvano-store.json";

    /// <summary>The folder of the startup probe's objects (spec 0047, AC-3).</summary>
    public const string ProbeFolder = "orvano-probe/";

    private const int MaxMarkerBytes = 64 * 1024;

    private static readonly TimeSpan ProbeCleanup = TimeSpan.FromSeconds(5);

    /// <summary>Keys per listing page, and so per batch delete (at most 1,000); tests make it small.</summary>
    public int PageSize { get; set; } = 1000;

    public string Location => $"the S3 bucket {s3.Bucket} at {s3.Endpoint} (Storage:S3:Bucket)";

    public bool KeepsMarker => true;

    public Task<StagedBlob> StageAsync(Stream source, long limit, CancellationToken cancellationToken) =>
        local.StageAsync(source, limit, cancellationToken);

    public async Task CommitAsync(StagedBlob staged, BlobKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(staged);
        await SendFileAsync(local.StagedPath(staged), Checked(key), staged.Size, staged.Sha256, cancellationToken).ConfigureAwait(false);
        await local.DiscardAsync(staged).ConfigureAwait(false);
    }

    public Task DiscardAsync(StagedBlob staged) => local.DiscardAsync(staged);

    public async Task<Stream?> OpenReadAsync(BlobKey key, CancellationToken cancellationToken)
    {
        var path = Checked(key);
        var head = await HeadAsync(path, cancellationToken).ConfigureAwait(false);
        return head is null ? null : new S3ReadStream(s3, path, head.ContentLength);
    }

    public async Task<bool> ExistsAsync(BlobKey key, CancellationToken cancellationToken) =>
        await HeadAsync(Checked(key), cancellationToken).ConfigureAwait(false) is not null;

    public async Task ProbeAsync(CancellationToken cancellationToken)
    {
        var key = ProbeFolder + Guid.NewGuid().ToString("N");
        var bytes = RandomNumberGenerator.GetBytes(32);
        await PutBytesAsync("put", key, bytes, createOnly: false, cancellationToken).ConfigureAwait(false);
        try
        {
            var back = await GetBytesAsync(key, bytes.Length, cancellationToken).ConfigureAwait(false);
            if (back is null || !back.AsSpan().SequenceEqual(bytes))
            {
                throw new BlobStoreUnavailableException("The file store answered other bytes than were written.", new S3StoreException("get", 200, "ProbeMismatch"));
            }
        }
        finally
        {
            // A canceled probe still tries to take its object away, but waits for that only briefly.
            using var brief = new CancellationTokenSource(ProbeCleanup);
            await DeleteKeyAsync(key, cancellationToken.IsCancellationRequested ? brief.Token : cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<string?> ReadMarkerAsync(CancellationToken cancellationToken)
    {
        var bytes = await GetBytesAsync(MarkerKey, MaxMarkerBytes, cancellationToken).ConfigureAwait(false);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    public Task<bool> TryWriteMarkerAsync(string text, CancellationToken cancellationToken) =>
        PutBytesAsync("marker", MarkerKey, Encoding.UTF8.GetBytes(text), createOnly: true, cancellationToken);

    public Task DeleteAsync(BlobKey key, CancellationToken cancellationToken) => DeleteKeyAsync(Checked(key), cancellationToken);

    public async Task DeletePrefixAsync(BucketPrefix prefix, CancellationToken cancellationToken)
    {
        var folder = Checked(prefix) + "/";
        await foreach (var page in ListPagesAsync(folder, delimiter: null, cancellationToken).ConfigureAwait(false))
        {
            var keys = (page.S3Objects ?? []).Select(entry => entry.Key).Where(key => key.StartsWith(folder, StringComparison.Ordinal)).ToList();
            if (keys.Count == 0)
            {
                continue;
            }

            var request = new DeleteObjectsRequest { BucketName = s3.Bucket, Objects = [.. keys.Select(key => new KeyVersion { Key = key })], Quiet = true };
            var response = await s3.CallAsync("delete_batch", folder, token => s3.Client.DeleteObjectsAsync(request, token), cancellationToken).ConfigureAwait(false);
            if (response.DeleteErrors is { Count: > 0 } errors)
            {
                var first = errors[0];
                LogBatchDeleteFailed(logger, folder, errors.Count, first.Code ?? "");
                throw new BlobStoreUnavailableException("The file store could not delete every file.", new S3StoreException("delete_batch", 200, first.Code ?? "DeleteError"));
            }
        }

        await AbortMultipartAsync(folder, cutoff: null, cancellationToken).ConfigureAwait(false);
        await local.DeletePrefixAsync(prefix, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<BucketPrefix> ListProjectsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var page in ListPagesAsync(LocalBlobStore.ProjectsFolder + "/", delimiter: "/", cancellationToken).ConfigureAwait(false))
        {
            foreach (var common in page.CommonPrefixes ?? [])
            {
                var path = common.TrimEnd('/');
                if (IsProject(path) && seen.Add(path))
                {
                    yield return new BucketPrefix(path);
                }
            }
        }

        // A deleted project whose only bytes are local upload parts is still swept.
        await foreach (var project in local.ListProjectsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (seen.Add(project.Path))
            {
                yield return project;
            }
        }
    }

    public async IAsyncEnumerable<(BlobKey Key, DateTimeOffset WrittenAt)> ListAsync(BucketPrefix project, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var page in ListPagesAsync(Checked(project) + "/", delimiter: null, cancellationToken).ConfigureAwait(false))
        {
            foreach (var entry in page.S3Objects ?? [])
            {
                if (BlobKey.TryParse(entry.Key, out var key))
                {
                    yield return (key.Value, Utc(entry.LastModified));
                }
            }
        }
    }

    public async Task<int> DeleteStaleStagedAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var removed = await local.DeleteStaleStagedAsync(cutoff, cancellationToken).ConfigureAwait(false);
        return removed + await AbortMultipartAsync(LocalBlobStore.ProjectsFolder + "/", cutoff, cancellationToken).ConfigureAwait(false);
    }

    public Task<AppendResult> AppendAsync(UploadKey key, long fromOffset, Stream source, long maxBytes, CancellationToken cancellationToken) =>
        local.AppendAsync(key, fromOffset, source, maxBytes, cancellationToken);

    public Task<byte[]> ReadHeadAsync(UploadKey key, int count, CancellationToken cancellationToken) =>
        local.ReadHeadAsync(key, count, cancellationToken);

    public Task<BlobDigest?> HashAsync(UploadKey key, CancellationToken cancellationToken) => local.HashAsync(key, cancellationToken);

    public Task CommitUploadAsync(UploadKey upload, BlobKey file, BlobDigest digest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(digest);
        return SendFileAsync(local.UploadPath(upload), Checked(file), digest.Size, digest.Sha256, cancellationToken);
    }

    // The part was kept by the send, so only the object goes.
    public Task UncommitUploadAsync(BlobKey file, UploadKey upload, CancellationToken cancellationToken) =>
        DeleteKeyAsync(Checked(file), cancellationToken);

    public Task DeleteUploadAsync(UploadKey key, CancellationToken cancellationToken) => local.DeleteUploadAsync(key, cancellationToken);

    public IAsyncEnumerable<(UploadKey Key, DateTimeOffset WrittenAt)> ListUploadsAsync(BucketPrefix project, CancellationToken cancellationToken) =>
        local.ListUploadsAsync(project, cancellationToken);

    /// <summary>The part size for a multipart upload of <paramref name="size"/> bytes: at least <see cref="MinPartSize"/>, in whole MiB, at most 10,000 parts.</summary>
    public long PartSize(long size)
    {
        var needed = (size + MaxParts - 1) / MaxParts;
        var rounded = (needed + StorageOptions.MiB - 1) / StorageOptions.MiB * StorageOptions.MiB;
        return Math.Max(MinPartSize, rounded);
    }

    // Sends a local file under a key: one PUT with a checksum, or a multipart upload with a Content-MD5 per part.
    private async Task SendFileAsync(string path, string key, long size, byte[] sha256, CancellationToken cancellationToken)
    {
        if (size <= SinglePutLimit)
        {
            var request = new PutObjectRequest { BucketName = s3.Bucket, Key = key, FilePath = path, ContentType = "application/octet-stream" };
            if (s3.Settings.Sha256Checksums)
            {
                request.ChecksumSHA256 = Convert.ToBase64String(sha256);
            }
            else
            {
                request.MD5Digest = await Md5Async(path, 0, size, cancellationToken).ConfigureAwait(false);
            }

            await s3.CallAsync("put", key, token => s3.Client.PutObjectAsync(request, token), cancellationToken).ConfigureAwait(false);
            return;
        }

        var start = new InitiateMultipartUploadRequest { BucketName = s3.Bucket, Key = key, ContentType = "application/octet-stream" };
        var started = await s3.CallAsync("multipart", key, token => s3.Client.InitiateMultipartUploadAsync(start, token), cancellationToken).ConfigureAwait(false);
        var uploadId = started.UploadId;
        try
        {
            var partSize = PartSize(size);
            var parts = new List<PartETag>();
            for (long position = 0, number = 1; position < size; position += partSize, number++)
            {
                var length = Math.Min(partSize, size - position);
                var part = new UploadPartRequest
                {
                    BucketName = s3.Bucket,
                    Key = key,
                    UploadId = uploadId,
                    PartNumber = (int)number,

                    // FilePath with FilePosition: an InputStream would ignore the position.
                    FilePath = path,
                    FilePosition = position,
                    PartSize = length,
                    MD5Digest = await Md5Async(path, position, length, cancellationToken).ConfigureAwait(false),
                };
                var sent = await s3.CallAsync("multipart", key, token => s3.Client.UploadPartAsync(part, token), cancellationToken).ConfigureAwait(false);
                parts.Add(new PartETag((int)number, sent.ETag));
            }

            var complete = new CompleteMultipartUploadRequest { BucketName = s3.Bucket, Key = key, UploadId = uploadId, PartETags = parts };
            await s3.CallAsync("multipart", key, token => s3.Client.CompleteMultipartUploadAsync(complete, token), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await AbortAsync(key, uploadId).ConfigureAwait(false);
            throw;
        }
    }

    private async Task AbortAsync(string key, string uploadId)
    {
        try
        {
            var abort = new AbortMultipartUploadRequest { BucketName = s3.Bucket, Key = key, UploadId = uploadId };
            await s3.CallOrAsync("abort_multipart", key, HttpStatusCode.NotFound, null!, token => s3.Client.AbortMultipartUploadAsync(abort, token), CancellationToken.None).ConfigureAwait(false);
        }
        catch (BlobStoreUnavailableException)
        {
            // Logged by the wrapper; the sweep aborts it after a day.
        }
    }

    // Aborts the open multipart uploads under a folder (all of them, or those started before the cutoff).
    private async Task<int> AbortMultipartAsync(string folder, DateTimeOffset? cutoff, CancellationToken cancellationToken)
    {
        var aborted = 0;
        string? keyMarker = null;
        string? uploadMarker = null;
        while (true)
        {
            var request = new ListMultipartUploadsRequest
            {
                BucketName = s3.Bucket,
                Prefix = folder,
                MaxUploads = PageSize,
                KeyMarker = keyMarker,
                UploadIdMarker = uploadMarker,
            };
            var page = await s3.CallAsync("list_multipart", folder, token => s3.Client.ListMultipartUploadsAsync(request, token), cancellationToken).ConfigureAwait(false);
            foreach (var upload in page.MultipartUploads ?? [])
            {
                if (upload.Key is null || !upload.Key.StartsWith(folder, StringComparison.Ordinal)
                    || (cutoff is { } before && Utc(upload.Initiated) >= before))
                {
                    continue;
                }

                var abort = new AbortMultipartUploadRequest { BucketName = s3.Bucket, Key = upload.Key, UploadId = upload.UploadId };
                await s3.CallOrAsync("abort_multipart", upload.Key, HttpStatusCode.NotFound, null!, token => s3.Client.AbortMultipartUploadAsync(abort, token), cancellationToken).ConfigureAwait(false);
                aborted++;
            }

            if (page.IsTruncated != true || (page.NextKeyMarker is null && page.NextUploadIdMarker is null))
            {
                return aborted;
            }

            (keyMarker, uploadMarker) = (page.NextKeyMarker, page.NextUploadIdMarker);
        }
    }

    private async IAsyncEnumerable<ListObjectsV2Response> ListPagesAsync(string prefix, string? delimiter, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? continuation = null;
        while (true)
        {
            var request = new ListObjectsV2Request
            {
                BucketName = s3.Bucket,
                Prefix = prefix,
                Delimiter = delimiter,
                MaxKeys = PageSize,
                ContinuationToken = continuation,
            };
            var page = await s3.CallAsync("list", prefix, token => s3.Client.ListObjectsV2Async(request, token), cancellationToken).ConfigureAwait(false);
            yield return page;
            if (page.IsTruncated != true || string.IsNullOrEmpty(page.NextContinuationToken))
            {
                yield break;
            }

            continuation = page.NextContinuationToken;
        }
    }

    private Task<GetObjectMetadataResponse?> HeadAsync(string key, CancellationToken cancellationToken)
    {
        var request = new GetObjectMetadataRequest { BucketName = s3.Bucket, Key = key };
        return s3.CallOrAsync<GetObjectMetadataResponse?>("head", key, HttpStatusCode.NotFound, null, async token => await s3.Client.GetObjectMetadataAsync(request, token).ConfigureAwait(false), cancellationToken);
    }

    private async Task<byte[]?> GetBytesAsync(string key, int max, CancellationToken cancellationToken)
    {
        var request = new GetObjectRequest { BucketName = s3.Bucket, Key = key };
        return await s3.CallOrAsync<byte[]?>(key == MarkerKey ? "marker" : "get", key, HttpStatusCode.NotFound, null, async token =>
        {
            using var response = await s3.Client.GetObjectAsync(request, token).ConfigureAwait(false);
            using var copy = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = await response.ResponseStream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                if (copy.Length + read > max)
                {
                    throw new IOException("The object is larger than expected.");
                }

                copy.Write(buffer, 0, read);
            }

            return copy.ToArray();
        }, cancellationToken).ConfigureAwait(false);
    }

    // A small object from memory; createOnly sends If-None-Match: * and answers false when the key already exists.
    private async Task<bool> PutBytesAsync(string operation, string key, byte[] bytes, bool createOnly, CancellationToken cancellationToken)
    {
        async Task<bool> PutAsync(CancellationToken token)
        {
            using var body = new MemoryStream(bytes, writable: false);
            var request = new PutObjectRequest { BucketName = s3.Bucket, Key = key, InputStream = body, AutoCloseStream = false, ContentType = "application/json" };
            if (s3.Settings.Sha256Checksums)
            {
                request.ChecksumSHA256 = Convert.ToBase64String(SHA256.HashData(bytes));
            }
            else
            {
                using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                md5.AppendData(bytes);
                request.MD5Digest = Convert.ToBase64String(md5.GetHashAndReset());
            }

            if (createOnly)
            {
                request.IfNoneMatch = "*";
            }

            await s3.Client.PutObjectAsync(request, token).ConfigureAwait(false);
            return true;
        }

        return createOnly
            ? await s3.CallOrAsync(operation, key, HttpStatusCode.PreconditionFailed, false, PutAsync, cancellationToken).ConfigureAwait(false)
            : await s3.CallAsync(operation, key, PutAsync, cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteKeyAsync(string key, CancellationToken cancellationToken)
    {
        var request = new DeleteObjectRequest { BucketName = s3.Bucket, Key = key };
        await s3.CallOrAsync<DeleteObjectResponse?>("delete", key, HttpStatusCode.NotFound, null, async token => await s3.Client.DeleteObjectAsync(request, token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    // Content-MD5 of a slice of a local file, read just before its send.
    private static async Task<string> Md5Async(string path, long position, long length, CancellationToken cancellationToken)
    {
        try
        {
            var stream = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read | FileShare.Delete,
                BufferSize = 0,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            });
            await using (stream.ConfigureAwait(false))
            {
                stream.Position = position;
                using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                var buffer = new byte[1024 * 1024];
                var left = length;
                while (left > 0)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        throw new IOException("The file is shorter than its recorded size.");
                    }

                    md5.AppendData(buffer, 0, read);
                    left -= read;
                }

                return Convert.ToBase64String(md5.GetHashAndReset());
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new BlobStoreUnavailableException("The storage folder cannot be read.", exception);
        }
    }

    private static bool IsProject(string path) =>
        BucketPrefix.IsWellFormed(path) && !path.Contains("/bkt_", StringComparison.Ordinal);

    // S3 times are UTC; the SDK may hand them back as local or unspecified kinds.
    private static DateTimeOffset Utc(DateTime? time) => time switch
    {
        null => DateTimeOffset.MinValue,
        { Kind: DateTimeKind.Local } local => new DateTimeOffset(local.ToUniversalTime(), TimeSpan.Zero),
        { } other => new DateTimeOffset(DateTime.SpecifyKind(other, DateTimeKind.Utc), TimeSpan.Zero),
    };

    private static string Checked(BlobKey key)
    {
        var path = key.Path;
        return BlobKey.IsWellFormed(path) ? path : throw new InvalidOperationException($"The blob key '{path}' does not match the key grammar.");
    }

    private static string Checked(BucketPrefix prefix) =>
        BucketPrefix.IsWellFormed(prefix.Path) ? prefix.Path : throw new InvalidOperationException($"The blob prefix '{prefix.Path}' does not match the prefix grammar.");

    [LoggerMessage(Level = LogLevel.Warning, Message = "The S3 store kept {Count} objects under '{Prefix}' in a batch delete, the first with error code {ErrorCode}")]
    private static partial void LogBatchDeleteFailed(ILogger logger, string prefix, int count, string errorCode);
}
