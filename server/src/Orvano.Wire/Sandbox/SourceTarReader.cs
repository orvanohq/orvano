using System.Formats.Tar;

namespace Orvano.Wire.Sandbox;

/// <summary>
/// Reads the entries of a tar nobody vouched for, with every entry's metadata bounded (specs 0053, 0055 and 0076). Long names, long
/// links and PAX records come in records of their own, which <see cref="TarReader"/> reads whole into memory before it
/// answers the entry they describe; here a record over <see cref="MaxMetadataBytes"/> is refused from its header, before it is
/// read. Whatever a damaged archive makes the reader throw arrives as <see cref="InvalidDataException"/>.
/// </summary>
public sealed class SourceTarReader : IAsyncDisposable
{
    /// <summary>The most bytes one entry's long name, long link or PAX record may hold.</summary>
    public const int MaxMetadataBytes = 1024 * 1024;

    private const int Block = 512;

    private readonly Guard _guard;
    private readonly TarReader _reader;
    private TarEntry? _last;

    /// <summary>Reads <paramref name="archive"/>, which stays open.</summary>
    public SourceTarReader(Stream archive)
    {
        ArgumentNullException.ThrowIfNull(archive);
        _guard = new Guard(archive);
        _reader = new TarReader(_guard, leaveOpen: true);
    }

    /// <summary>The next entry, its data read from the archive as the caller reads it, or null at the end.</summary>
    /// <exception cref="InvalidDataException">The archive is damaged, or an entry's metadata is over the cap.</exception>
    /// <exception cref="NotSupportedException">An entry type <see cref="TarReader"/> does not read, such as a sparse file.</exception>
    public async ValueTask<TarEntry?> GetNextEntryAsync(CancellationToken cancellationToken)
    {
        // What the caller left unread of the last entry goes first, so all the reader reads next is headers and metadata.
        if (_last?.DataStream is { CanRead: true } rest)
        {
            await rest.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
        }

        _guard.StartWindow();
        try
        {
            _last = await _reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or OutOfMemoryException or OverflowException)
        {
            throw new InvalidDataException("The archive is not a readable tar.", exception);
        }
        finally
        {
            _guard.EndWindow();
        }

        return _last;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _reader.DisposeAsync();

    /// <summary>
    /// Watches what the reader reads between two entries: the rest of a data block, then headers, each metadata header
    /// followed by its record. It follows those blocks itself, and as a second bound counts every byte of the window.
    /// </summary>
    private sealed class Guard(Stream inner) : Stream
    {
        // A GNU long link and long name may both precede one entry, with a header each and the entry's own.
        private const long MaxWindow = (2 * (MaxMetadataBytes + (2L * Block))) + (2 * Block);

        private readonly byte[] _header = new byte[Block];
        private long _position;
        private long _window;
        private long _skip;
        private bool _open;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public void StartWindow()
        {
            _open = true;
            _window = 0;
            _skip = (Block - (_position % Block)) % Block;
        }

        public void EndWindow() => _open = false;

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            Watch(buffer[..read]);
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Watch(buffer.Span[..read]);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private void Watch(ReadOnlySpan<byte> bytes)
        {
            var start = _position;
            _position += bytes.Length;
            if (!_open)
            {
                return;
            }

            _window += bytes.Length;
            if (_window > MaxWindow)
            {
                throw TooLarge();
            }

            while (bytes.Length > 0)
            {
                if (_skip > 0)
                {
                    var skipped = (int)Math.Min(_skip, bytes.Length);
                    _skip -= skipped;
                    start += skipped;
                    bytes = bytes[skipped..];
                    continue;
                }

                var at = (int)(start % Block);
                var taken = Math.Min(Block - at, bytes.Length);
                bytes[..taken].CopyTo(_header.AsSpan(at));
                start += taken;
                bytes = bytes[taken..];
                if (at + taken == Block && _header[156] is (byte)'x' or (byte)'g' or (byte)'L' or (byte)'K')
                {
                    var size = Size(_header.AsSpan(124, 12));
                    if (size is < 0 or > MaxMetadataBytes)
                    {
                        throw TooLarge();
                    }

                    _skip = (size + Block - 1) / Block * Block;
                }
            }
        }

        // The size field: base 256 when its first bit is set, else octal digits among spaces and NULs. A field that is
        // neither counts as 0: the reader refuses it.
        private static long Size(ReadOnlySpan<byte> field)
        {
            if ((field[0] & 0x80) != 0)
            {
                return field[0] == 0x80 && field[1..4].IndexOfAnyExcept((byte)0) < 0
                    ? System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(field[4..])
                    : long.MaxValue;
            }

            long size = 0;
            foreach (var digit in field.Trim(" \0"u8))
            {
                if (digit is < (byte)'0' or > (byte)'7')
                {
                    return 0;
                }

                size = (size * 8) + (digit - '0');
            }

            return size;
        }

        private static InvalidDataException TooLarge() => new($"An entry's metadata is over {MaxMetadataBytes} bytes.");
    }
}
