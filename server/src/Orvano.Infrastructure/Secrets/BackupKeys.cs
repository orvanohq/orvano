using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Orvano.Infrastructure.Secrets;

/// <summary>
/// The keys of backups (spec 0092, AC-3). Each backup gets a fresh random 32 byte data key, wrapped by the current master
/// key with spec 0009's format (scope instance, the data key ID the backup's own ID), so a backup opens on any server
/// that has the master key that wrapped it, and on no other. The rotation job never rewraps a backup.
/// </summary>
public sealed class BackupKeys
{
    private readonly MasterKeyring _keyring;

    internal BackupKeys(MasterKeyring keyring) => _keyring = keyring;

    /// <summary>The ID of the master key new backups are wrapped with.</summary>
    public string CurrentMasterKeyId => _keyring.CurrentId;

    /// <summary>Whether a master key with this ID is configured (current or previous).</summary>
    public bool IsConfigured(string masterKeyId) => !string.IsNullOrEmpty(masterKeyId) && _keyring.Contains(masterKeyId);

    /// <summary>A new data key for a backup, wrapped by the current master key.</summary>
    public BackupKey Create(Guid backupId)
    {
        var dataKey = SecretFormat.NewDataKey();
        var wrapped = _keyring.Wrap(backupId, SecretScope.Instance, dataKey);
        return new BackupKey(backupId, _keyring.CurrentId, Convert.ToBase64String(wrapped), dataKey);
    }

    /// <summary>
    /// Opens a backup's data key. Throws <see cref="BackupKeyMissingException"/> when the master key is not configured,
    /// and <see cref="CryptographicException"/> when the wrapped key does not open (a changed manifest or another key).
    /// </summary>
    public BackupKey Open(Guid backupId, string masterKeyId, string wrappedKey)
    {
        if (!IsConfigured(masterKeyId))
        {
            throw new BackupKeyMissingException(masterKeyId);
        }

        byte[] wrapped;
        try
        {
            wrapped = Convert.FromBase64String(wrappedKey);
        }
        catch (FormatException exception)
        {
            throw new CryptographicException("The backup's wrapped key is not base64.", exception);
        }

        try
        {
            return new BackupKey(backupId, masterKeyId, wrappedKey, _keyring.Unwrap(masterKeyId, backupId, SecretScope.Instance, wrapped));
        }
        catch (SecretProtectionException exception)
        {
            throw new CryptographicException("The backup's data key does not open with its master key.", exception);
        }
    }
}

/// <summary>The master key that wrapped a backup is not configured on this server.</summary>
public sealed class BackupKeyMissingException : Exception
{
    /// <summary>Creates the exception.</summary>
    public BackupKeyMissingException()
        : base("The master key that wrapped this backup is not configured.")
    {
        MasterKeyId = "";
    }

    /// <summary>Creates the exception for a master key ID (not secret).</summary>
    public BackupKeyMissingException(string masterKeyId)
        : base($"The master key '{masterKeyId}' that wrapped this backup is not configured. Add it to ORVANO_PREVIOUS_MASTER_KEYS.")
    {
        MasterKeyId = masterKeyId;
    }

    /// <summary>Creates the exception with a message.</summary>
    public BackupKeyMissingException(string message, Exception innerException)
        : base(message, innerException)
    {
        MasterKeyId = "";
    }

    /// <summary>The missing master key's ID.</summary>
    public string MasterKeyId { get; }
}

/// <summary>
/// One backup's open data key: encrypts and decrypts its files and signs its manifest. Dispose it to wipe the key.
/// </summary>
public sealed class BackupKey : IDisposable
{
    /// <summary>The bytes every backup file starts with.</summary>
    public static ReadOnlySpan<byte> Magic => "ORVBK1"u8;

    /// <summary>The plaintext size of one segment: 1 MiB.</summary>
    public const int SegmentSize = 1024 * 1024;

    internal const int TagSize = 16;

    internal const int PrefixSize = 7;

    private readonly byte[] _dataKey;

    internal BackupKey(Guid backupId, string masterKeyId, string wrappedKey, byte[] dataKey)
    {
        BackupId = backupId;
        MasterKeyId = masterKeyId;
        WrappedKey = wrappedKey;
        _dataKey = dataKey;
    }

    /// <summary>The backup this key belongs to.</summary>
    public Guid BackupId { get; }

    /// <summary>The master key that wraps it (not secret).</summary>
    public string MasterKeyId { get; }

    /// <summary>The data key wrapped by that master key, base64 (safe to store in the manifest).</summary>
    public string WrappedKey { get; }

    /// <summary>
    /// A write only stream that encrypts what is written into <paramref name="output"/> as the backup file
    /// <paramref name="fileName"/>. Call <see cref="BackupEncryptStream.FinishAsync"/> to write the last segment; disposing
    /// without it leaves the file unfinished (it then fails to open). <paramref name="output"/> stays open.
    /// </summary>
    public BackupEncryptStream Encrypt(Stream output, string fileName)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        return new BackupEncryptStream(output, DeriveFileKey(fileName), AssociatedData(fileName));
    }

    /// <summary>
    /// A read only stream that decrypts the backup file <paramref name="fileName"/> from <paramref name="input"/>. A
    /// changed, reordered, cut or swapped segment throws <see cref="CryptographicException"/>; <paramref name="input"/>
    /// stays open.
    /// </summary>
    public Stream Decrypt(Stream input, string fileName)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        return new BackupDecryptStream(input, DeriveFileKey(fileName), AssociatedData(fileName));
    }

    /// <summary>The manifest's MAC: HMAC-SHA256 under the key derived with <c>orvano/backup/manifest/v1</c>, as lowercase hex.</summary>
    public string Mac(ReadOnlySpan<byte> manifest)
    {
        var key = Derive("orvano/backup/manifest/v1");
        try
        {
            return Convert.ToHexStringLower(HMACSHA256.HashData(key, manifest));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Whether <paramref name="mac"/> is the manifest's MAC, compared in constant time.</summary>
    public bool VerifyMac(ReadOnlySpan<byte> manifest, string mac)
    {
        ArgumentNullException.ThrowIfNull(mac);
        var expected = Encoding.ASCII.GetBytes(Mac(manifest));
        var given = Encoding.ASCII.GetBytes(mac);
        return CryptographicOperations.FixedTimeEquals(expected, given);
    }

    /// <inheritdoc />
    public void Dispose() => CryptographicOperations.ZeroMemory(_dataKey);

    private byte[] DeriveFileKey(string fileName) => Derive($"orvano/backup/{fileName}/v1");

    private byte[] Derive(string label) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, _dataKey, 32, salt: [], info: Encoding.UTF8.GetBytes(label));

    private byte[] AssociatedData(string fileName) => Encoding.UTF8.GetBytes($"orvano/backup\n{BackupId:D}\n{fileName}");

    internal static void Nonce(Span<byte> nonce, ReadOnlySpan<byte> prefix, uint counter, bool last)
    {
        prefix.CopyTo(nonce);
        BinaryPrimitives.WriteUInt32BigEndian(nonce[PrefixSize..], counter);
        nonce[11] = last ? (byte)1 : (byte)0;
    }
}

/// <summary>Encrypts a backup file as it is written: the magic, the 7 byte nonce prefix, then sealed 1 MiB segments.</summary>
public sealed class BackupEncryptStream : Stream
{
    private readonly Stream _output;
    private readonly AesGcm _aes;
    private readonly byte[] _associatedData;
    private readonly byte[] _prefix = new byte[BackupKey.PrefixSize];
    private readonly byte[] _plain = GC.AllocateArray<byte>(BackupKey.SegmentSize, pinned: true);
    private readonly byte[] _sealed = new byte[BackupKey.SegmentSize + BackupKey.TagSize];
    private int _filled;
    private uint _counter;
    private bool _headerWritten;
    private bool _finished;

    internal BackupEncryptStream(Stream output, byte[] key, byte[] associatedData)
    {
        _output = output;
        _aes = new AesGcm(key, BackupKey.TagSize);
        CryptographicOperations.ZeroMemory(key);
        _associatedData = associatedData;
        RandomNumberGenerator.Fill(_prefix);
    }

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => !_finished;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        await WriteHeaderAsync(cancellationToken).ConfigureAwait(false);
        while (!buffer.IsEmpty)
        {
            if (_filled == _plain.Length)
            {
                // A full segment is sealed only once more data proves it is not the last one.
                await SealAsync(last: false, cancellationToken).ConfigureAwait(false);
            }

            var take = Math.Min(buffer.Length, _plain.Length - _filled);
            buffer.Span[..take].CopyTo(_plain.AsSpan(_filled));
            _filled += take;
            buffer = buffer[take..];
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>Writes the last segment. Further writes fail.</summary>
    public async Task FinishAsync(CancellationToken cancellationToken)
    {
        if (_finished)
        {
            return;
        }

        await WriteHeaderAsync(cancellationToken).ConfigureAwait(false);
        await SealAsync(last: true, cancellationToken).ConfigureAwait(false);
        _finished = true;
        await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _finished = true;
            CryptographicOperations.ZeroMemory(_plain);
            _aes.Dispose();
        }

        base.Dispose(disposing);
    }

    private async ValueTask WriteHeaderAsync(CancellationToken cancellationToken)
    {
        if (_headerWritten)
        {
            return;
        }

        _headerWritten = true;
        var header = new byte[BackupKey.Magic.Length + BackupKey.PrefixSize];
        BackupKey.Magic.CopyTo(header);
        _prefix.CopyTo(header, BackupKey.Magic.Length);
        await _output.WriteAsync(header, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask SealAsync(bool last, CancellationToken cancellationToken)
    {
        if (_counter == uint.MaxValue)
        {
            throw new InvalidOperationException("A backup file has more segments than its counter allows.");
        }

        var nonce = new byte[12];
        BackupKey.Nonce(nonce, _prefix, _counter, last);
        _aes.Encrypt(nonce, _plain.AsSpan(0, _filled), _sealed.AsSpan(0, _filled), _sealed.AsSpan(_filled, BackupKey.TagSize), _associatedData);
        await _output.WriteAsync(_sealed.AsMemory(0, _filled + BackupKey.TagSize), cancellationToken).ConfigureAwait(false);
        CryptographicOperations.ZeroMemory(_plain.AsSpan(0, _filled));
        _counter++;
        _filled = 0;
    }
}

/// <summary>Decrypts a backup file as it is read, checking every segment's tag, its order and the last segment flag.</summary>
internal sealed class BackupDecryptStream : Stream
{
    private readonly Stream _input;
    private readonly AesGcm _aes;
    private readonly byte[] _associatedData;
    private readonly byte[] _prefix = new byte[BackupKey.PrefixSize];

    // One sealed segment plus one byte of look ahead, which tells whether more segments follow.
    private readonly byte[] _sealed = new byte[BackupKey.SegmentSize + BackupKey.TagSize + 1];
    private readonly byte[] _plain = GC.AllocateArray<byte>(BackupKey.SegmentSize, pinned: true);
    private int _sealedFilled;
    private int _plainOffset;
    private int _plainLength;
    private uint _counter;
    private bool _headerRead;
    private bool _done;

    public BackupDecryptStream(Stream input, byte[] key, byte[] associatedData)
    {
        _input = input;
        _aes = new AesGcm(key, BackupKey.TagSize);
        CryptographicOperations.ZeroMemory(key);
        _associatedData = associatedData;
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }

        while (_plainOffset == _plainLength)
        {
            if (_done)
            {
                return 0;
            }

            await OpenNextAsync(cancellationToken).ConfigureAwait(false);
        }

        var take = Math.Min(buffer.Length, _plainLength - _plainOffset);
        _plain.AsMemory(_plainOffset, take).CopyTo(buffer);
        _plainOffset += take;
        return take;
    }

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
            CryptographicOperations.ZeroMemory(_plain);
            _aes.Dispose();
        }

        base.Dispose(disposing);
    }

    private async ValueTask OpenNextAsync(CancellationToken cancellationToken)
    {
        if (!_headerRead)
        {
            var header = new byte[BackupKey.Magic.Length + BackupKey.PrefixSize];
            if (await FillAsync(header, 0, header.Length, cancellationToken).ConfigureAwait(false) != header.Length
                || !header.AsSpan(0, BackupKey.Magic.Length).SequenceEqual(BackupKey.Magic))
            {
                throw new CryptographicException("This is not an Orvano backup file.");
            }

            header.AsSpan(BackupKey.Magic.Length).CopyTo(_prefix);
            _headerRead = true;
        }

        // Fill one whole sealed segment plus the look ahead byte (kept from the last round, if any).
        var want = _sealed.Length;
        _sealedFilled += await FillAsync(_sealed, _sealedFilled, want - _sealedFilled, cancellationToken).ConfigureAwait(false);
        var last = _sealedFilled < want;
        var segment = last ? _sealedFilled : want - 1;
        if (segment < BackupKey.TagSize)
        {
            throw new CryptographicException("The backup file is cut short.");
        }

        var length = segment - BackupKey.TagSize;
        var nonce = new byte[12];
        BackupKey.Nonce(nonce, _prefix, _counter, last);
        try
        {
            _aes.Decrypt(nonce, _sealed.AsSpan(0, length), _sealed.AsSpan(length, BackupKey.TagSize), _plain.AsSpan(0, length), _associatedData);
        }
        catch (AuthenticationTagMismatchException exception)
        {
            throw new CryptographicException("A segment of the backup file does not open: it was changed, cut, moved or belongs to another file.", exception);
        }

        _plainOffset = 0;
        _plainLength = length;
        _counter++;
        if (last)
        {
            _done = true;
            _sealedFilled = 0;
        }
        else
        {
            _sealed[0] = _sealed[want - 1];
            _sealedFilled = 1;
        }
    }

    private async ValueTask<int> FillAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < count)
        {
            var read = await _input.ReadAsync(buffer.AsMemory(offset + total, count - total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
