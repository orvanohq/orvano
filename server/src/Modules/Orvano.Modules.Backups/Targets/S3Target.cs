using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;
using Orvano.Modules.Backups.Engine;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Backups.Targets;

/// <summary>
/// The S3 target (spec 0092, AC-4): the prefix <c>&lt;Backups:S3:Prefix&gt;&lt;bkp_id&gt;/</c> in the backups' own bucket,
/// each file a multipart upload in the parts of a <see cref="PartPlan"/>, the manifest a single <c>PUT</c> written last. A failed run aborts its open
/// upload and deletes what it wrote. Errors become <see cref="BackupTargetException"/> with the store's status and code
/// only; no credential, key or message of the store is logged or answered.
/// </summary>
internal sealed class S3Target : IBackupTarget, IDisposable
{
    private readonly AmazonS3Client _client;
    private readonly string _bucket;
    private readonly string _prefix;

    public S3Target(IOptions<BackupsOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var settings = options.Value.S3;
        _bucket = settings.Bucket ?? "";
        _prefix = settings.Prefix ?? "";
        var config = new AmazonS3Config
        {
            ForcePathStyle = settings.UsesPathStyle,
            Timeout = TimeSpan.FromMinutes(10),
            RetryMode = RequestRetryMode.Standard,
            MaxErrorRetry = 3,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        if (string.IsNullOrWhiteSpace(settings.ServiceUrl))
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(settings.Region);
        }
        else
        {
            config.ServiceURL = new Uri(settings.ServiceUrl).GetLeftPart(UriPartial.Authority);
            config.AuthenticationRegion = settings.SigningRegion;
        }

        _client = settings.HasKeys
            ? new AmazonS3Client(new BasicAWSCredentials(settings.AccessKeyId, settings.SecretAccessKey), config)
            : new AmazonS3Client(config);
    }

    public string Name => BackupsOptions.S3Target;

    /// <summary>Chooses a file's parts from its expected size. Tests use smaller ones.</summary>
    internal Func<long, PartPlan> Plan { get; set; } = PartPlan.For;

    public Task<IBackupWriter> BeginAsync(BackupId id, CancellationToken cancellationToken) =>
        Task.FromResult<IBackupWriter>(new Writer(this, id));

    public async Task<byte[]?> ReadManifestAsync(BackupId id, CancellationToken cancellationToken) =>
        await CallAsync(async token =>
        {
            try
            {
                using var response = await _client.GetObjectAsync(_bucket, Key(id, BackupManifest.FileName), token).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                await response.ResponseStream.CopyToAsync(buffer, token).ConfigureAwait(false);
                return buffer.ToArray();
            }
            catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }, cancellationToken).ConfigureAwait(false);

    public async Task<Stream> OpenReadAsync(BackupId id, string fileName, CancellationToken cancellationToken) =>
        await CallAsync(async token =>
        {
            var response = await _client.GetObjectAsync(_bucket, Key(id, fileName), token).ConfigureAwait(false);
            return (Stream)new OwnedStream(response.ResponseStream, response);
        }, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<(BackupId Id, DateTimeOffset LastWrite, bool Complete)>> ListAsync(CancellationToken cancellationToken)
    {
        var found = new Dictionary<BackupId, (DateTimeOffset LastWrite, bool Complete)>();
        string? token = null;
        do
        {
            var page = await CallAsync(t => _client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = _bucket,
                Prefix = _prefix,
                ContinuationToken = token,
            }, t), cancellationToken).ConfigureAwait(false);
            foreach (var item in page.S3Objects ?? [])
            {
                var rest = item.Key[_prefix.Length..];
                var slash = rest.IndexOf('/', StringComparison.Ordinal);
                if (slash <= 0 || !BackupId.TryParse(rest[..slash], null, out var id) || id.ToString() != rest[..slash])
                {
                    continue;
                }

                var modified = new DateTimeOffset(DateTime.SpecifyKind(item.LastModified ?? DateTime.UtcNow, DateTimeKind.Utc));
                var complete = rest[(slash + 1)..] == BackupManifest.FileName;
                found[id] = found.TryGetValue(id, out var seen)
                    ? (modified > seen.LastWrite ? modified : seen.LastWrite, seen.Complete || complete)
                    : (modified, complete);
            }

            token = page.IsTruncated == true ? page.NextContinuationToken : null;
        }
        while (token is not null);

        return [.. found.Select(f => (f.Key, f.Value.LastWrite, f.Value.Complete))];
    }

    public async Task DeleteAsync(BackupId id, CancellationToken cancellationToken)
    {
        // The manifest first, so a half deleted backup is never complete.
        await CallAsync(t => _client.DeleteObjectAsync(_bucket, Key(id, BackupManifest.FileName), t), cancellationToken).ConfigureAwait(false);
        string? token = null;
        do
        {
            var page = await CallAsync(t => _client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = _bucket,
                Prefix = Key(id, ""),
                ContinuationToken = token,
            }, t), cancellationToken).ConfigureAwait(false);
            var keys = (page.S3Objects ?? []).Select(o => new KeyVersion { Key = o.Key }).ToList();
            if (keys.Count > 0)
            {
                await CallAsync(t => _client.DeleteObjectsAsync(new DeleteObjectsRequest { BucketName = _bucket, Objects = keys, Quiet = true }, t), cancellationToken).ConfigureAwait(false);
            }

            token = page.IsTruncated == true ? page.NextContinuationToken : null;
        }
        while (token is not null);

        await AbortUploadsAsync(Key(id, ""), DateTimeOffset.MaxValue, cancellationToken).ConfigureAwait(false);
    }

    public Task CleanLeftoversAsync(DateTimeOffset before, CancellationToken cancellationToken) => AbortUploadsAsync(_prefix, before, cancellationToken);

    public void Dispose() => _client.Dispose();

    private async Task AbortUploadsAsync(string prefix, DateTimeOffset before, CancellationToken cancellationToken)
    {
        string? keyMarker = null;
        string? uploadMarker = null;
        do
        {
            var page = await CallAsync(t => _client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest
            {
                BucketName = _bucket,
                Prefix = prefix,
                KeyMarker = keyMarker,
                UploadIdMarker = uploadMarker,
            }, t), cancellationToken).ConfigureAwait(false);
            foreach (var upload in page.MultipartUploads ?? [])
            {
                if (upload.Initiated is { } initiated && new DateTimeOffset(DateTime.SpecifyKind(initiated, DateTimeKind.Utc)) >= before)
                {
                    continue;
                }

                await CallAsync(t => _client.AbortMultipartUploadAsync(_bucket, upload.Key, upload.UploadId, t), cancellationToken).ConfigureAwait(false);
            }

            keyMarker = page.IsTruncated == true ? page.NextKeyMarker : null;
            uploadMarker = page.IsTruncated == true ? page.NextUploadIdMarker : null;
        }
        while (keyMarker is not null);
    }

    private string Key(BackupId id, string fileName) => $"{_prefix}{id}/{fileName}";

    private static async Task<T> CallAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AmazonServiceException exception) when (exception.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            throw new BackupTargetException(FailureReasonsLocal.Unwritable,
                $"The backup bucket refused the call ({(int)exception.StatusCode} {exception.ErrorCode}).");
        }
        catch (Exception exception) when (exception is AmazonServiceException or AmazonClientException or HttpRequestException or IOException or TimeoutException or OperationCanceledException)
        {
            var status = exception is AmazonServiceException service ? $"{(int)service.StatusCode} {service.ErrorCode}" : exception.GetType().Name;
            throw new BackupTargetException(FailureReasonsLocal.Unavailable, $"The backup bucket could not be reached ({status}).");
        }
    }

    private static Task<bool> CallAsync(Func<CancellationToken, Task> call, CancellationToken cancellationToken) =>
        CallAsync(async t =>
        {
            await call(t).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    private sealed class Writer(S3Target target, BackupId id) : IBackupWriter
    {
        private readonly List<UploadFile> _open = [];

        public async Task<ITargetFile> CreateFileAsync(string fileName, long expected, CancellationToken cancellationToken)
        {
            var key = target.Key(id, fileName);
            var started = await CallAsync(t => target._client.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest
            {
                BucketName = target._bucket,
                Key = key,
                ContentType = "application/octet-stream",
            }, t), cancellationToken).ConfigureAwait(false);
            var file = new UploadFile(target, key, started.UploadId, target.Plan(expected));
            _open.Add(file);
            return file;
        }

        public Task WriteManifestAsync(byte[] manifest, CancellationToken cancellationToken) =>
            CallAsync(t => target._client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = target._bucket,
                Key = target.Key(id, BackupManifest.FileName),
                InputStream = new MemoryStream(manifest, writable: false),
                ContentType = "application/json",
            }, t), cancellationToken);

        public async Task AbortAsync(CancellationToken cancellationToken)
        {
            foreach (var file in _open)
            {
                await file.AbortAsync(cancellationToken).ConfigureAwait(false);
            }

            await target.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A multipart upload fed by a write stream that sends a part each time its buffer, one part long, is full.</summary>
    private sealed class UploadFile(S3Target target, string key, string uploadId, PartPlan plan) : Stream, ITargetFile
    {
        private byte[] _buffer = new byte[plan.SizeOf(1)];
        private readonly List<PartETag> _parts = [];
        private int _filled;
        private bool _done;

        public Stream Stream => this;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => !_done;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_done, this);
            while (!buffer.IsEmpty)
            {
                var take = Math.Min(buffer.Length, _buffer.Length - _filled);
                buffer.Span[..take].CopyTo(_buffer.AsSpan(_filled));
                _filled += take;
                buffer = buffer[take..];
                if (_filled == _buffer.Length)
                {
                    await SendPartAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public async Task CompleteAsync(CancellationToken cancellationToken)
        {
            if (_filled > 0 || _parts.Count == 0)
            {
                await SendPartAsync(cancellationToken).ConfigureAwait(false);
            }

            await CallAsync(t => target._client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = target._bucket,
                Key = key,
                UploadId = uploadId,
                PartETags = _parts,
            }, t), cancellationToken).ConfigureAwait(false);
            _done = true;
            _buffer = [];
        }

        public async Task AbortAsync(CancellationToken cancellationToken)
        {
            if (_done)
            {
                return;
            }

            _done = true;
            _buffer = [];
            try
            {
                await target._client.AbortMultipartUploadAsync(target._bucket, key, uploadId, cancellationToken).ConfigureAwait(false);
            }
            catch (AmazonServiceException)
            {
                // The trim aborts leftovers older than a day.
            }
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override ValueTask DisposeAsync() => base.DisposeAsync();

        private async Task SendPartAsync(CancellationToken cancellationToken)
        {
            var number = _parts.Count + 1;
            var response = await CallAsync(t => target._client.UploadPartAsync(new UploadPartRequest
            {
                BucketName = target._bucket,
                Key = key,
                UploadId = uploadId,
                PartNumber = number,
                PartSize = _filled,
                InputStream = new MemoryStream(_buffer, 0, _filled, writable: false),
            }, t), cancellationToken).ConfigureAwait(false);
            _parts.Add(new PartETag(number, response.ETag));
            _filled = 0;
            if (plan.SizeOf(number + 1) is var next && next != _buffer.Length)
            {
                // Let go of the old buffer first, so the two are not both needed.
                _buffer = [];
                _buffer = new byte[next];
            }
        }
    }

    /// <summary>A response stream that disposes its response with it.</summary>
    private sealed class OwnedStream(Stream inner, IDisposable owner) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                owner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
