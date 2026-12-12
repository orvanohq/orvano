namespace Orvano.Executor.Egress;

/// <summary>
/// A read only stream that hands out bytes already read (past a <c>CONNECT</c> head, or one byte taken back) before the
/// rest of <paramref name="inner"/>. The API route's tunnel (spec 0062, AC-16) reads its one request through it.
/// </summary>
internal sealed class PrefixedStream(byte[] prefix, Stream inner) : Stream
{
    private byte[] _prefix = prefix;
    private int _offset;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>Reads one byte, or answers -1 at the end of the stream.</summary>
    public async Task<int> ReadByteAsync(CancellationToken ct)
    {
        var one = new byte[1];
        return await ReadAsync(one, ct) == 0 ? -1 : one[0];
    }

    /// <summary>Puts <paramref name="value"/> back in front of the bytes not read yet.</summary>
    public void Unread(byte value)
    {
        _prefix = [value, .. _prefix.AsSpan(_offset)];
        _offset = 0;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_offset < _prefix.Length)
        {
            var n = Math.Min(buffer.Length, _prefix.Length - _offset);
            _prefix.AsMemory(_offset, n).CopyTo(buffer);
            _offset += n;
            return n;
        }

        return await inner.ReadAsync(buffer, cancellationToken);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_offset < _prefix.Length)
        {
            var n = Math.Min(count, _prefix.Length - _offset);
            Array.Copy(_prefix, _offset, buffer, offset, n);
            _offset += n;
            return n;
        }

        return inner.Read(buffer, offset, count);
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
