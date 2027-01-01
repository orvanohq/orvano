namespace Orvano.Cli.Core;

/// <summary>The body of a download broke off while it was read, so a failure of whatever it was copied to is not mistaken for one.</summary>
internal sealed class DownloadBrokeOffException(Exception inner) : Exception(inner.Message, inner);

/// <summary>
/// A read only stream that cancels <paramref name="watch"/> when no byte arrives for <paramref name="idle"/> (spec
/// 0070: a download may be large, so it has no total timeout, only an idle one), and fails with
/// <see cref="DownloadBrokeOffException"/> when a read does.
/// </summary>
internal sealed class IdleStream(Stream inner, TimeSpan idle, CancellationTokenSource watch) : Stream
{
    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, watch.Token);
        linked.CancelAfter(idle);
        try
        {
            return await inner.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await watch.CancelAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception e) when (e is IOException or HttpRequestException)
        {
            throw new DownloadBrokeOffException(e);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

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
        }

        base.Dispose(disposing);
    }
}
