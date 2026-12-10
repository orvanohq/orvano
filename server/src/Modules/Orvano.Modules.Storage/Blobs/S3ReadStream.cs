using System.Net;
using Amazon.S3.Model;

namespace Orvano.Modules.Storage.Blobs;

/// <summary>
/// A read only, seekable stream over one S3 object of a known length (spec 0047, AC-7). Nothing is fetched until the
/// first read, which sends a <c>GET</c> from the current position to the end (ranged when the position is not 0), so a
/// <c>304</c> or a <c>Range</c> answer never reads the whole object. A seek closes the open response; the next read
/// sends a new ranged <c>GET</c>.
/// </summary>
internal sealed class S3ReadStream(S3Client s3, string key, long length) : Stream
{
    private GetObjectResponse? _response;
    private Stream? _body;
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        ArgumentOutOfRangeException.ThrowIfNegative(target, nameof(offset));
        if (target != _position)
        {
            CloseResponse();
            _position = target;
        }

        return _position;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position >= length || buffer.Length == 0)
        {
            return 0;
        }

        if (_body is null)
        {
            var request = new GetObjectRequest { BucketName = s3.Bucket, Key = key };
            if (_position > 0)
            {
                request.ByteRange = new ByteRange(_position, length - 1);
            }

            // A 404 here means the object was deleted between the HEAD and the read.
            _response = await s3.CallOrAsync<GetObjectResponse?>("get", key, HttpStatusCode.NotFound, null, async token => await s3.Client.GetObjectAsync(request, token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false)
                ?? throw new BlobStoreUnavailableException("The file's bytes are missing from the store.");

            _body = _response.ResponseStream;
        }

        var read = await _body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        _position += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CloseResponse();
        }

        base.Dispose(disposing);
    }

    private void CloseResponse()
    {
        _body?.Dispose();
        _response?.Dispose();
        _body = null;
        _response = null;
    }
}
