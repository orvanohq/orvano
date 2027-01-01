using System.Formats.Tar;
using System.Security.Cryptography;
using Orvano.Modules.Sites.Files;

namespace Orvano.Modules.Sites.Deployments;

/// <summary>
/// The plain tar a <c>nextjs</c> upload becomes (spec 0082, AC-2): entries go to a private staging file under
/// <c>tmp/</c> as <see cref="SiteArchive"/> reads them, then <see cref="FinishAsync"/> copies them into the final file
/// with the single top folder stripped, GNU format (long names without PAX records), no owners, modes at most
/// <c>0755</c> with setuid, setgid and sticky cleared, counting its size and SHA-256. Dispose deletes both files unless
/// the final one was placed.
/// </summary>
internal sealed class SourceTar : IAsyncDisposable
{
    public const UnixFileMode MaxMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    public const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private readonly SiteFiles _files;
    private readonly string _stagingPath;
    private readonly FileStream _staging;
    private readonly TarWriter _writer;
    private string? _finalPath;
    private long _maxBytes = long.MaxValue;
    private Func<long, Exception>? _tooLarge;

    public SourceTar(SiteFiles files)
    {
        _files = files;
        (_stagingPath, _staging) = files.CreateTemp("stage");
        _writer = new TarWriter(_staging, TarEntryFormat.Gnu, leaveOpen: true);
    }

    /// <summary>The final tar's size in bytes, once finished.</summary>
    public long Size { get; private set; }

    /// <summary>The final tar's SHA-256 in lowercase hex, once finished.</summary>
    public string Sha256 { get; private set; } = "";

    public void AddFolder(string path) =>
        _writer.WriteEntry(new GnuTarEntry(TarEntryType.Directory, path + "/") { Mode = MaxMode, ModificationTime = DateTimeOffset.UnixEpoch });

    /// <summary>Adds a file whose bytes are in <paramref name="data"/>, a seekable buffer at position 0.</summary>
    public Task AddFileAsync(string path, UnixFileMode mode, Stream data, CancellationToken cancellationToken) =>
        _writer.WriteEntryAsync(new GnuTarEntry(TarEntryType.RegularFile, path)
        {
            Mode = (mode & MaxMode) | UnixFileMode.UserRead | UnixFileMode.UserWrite,
            ModificationTime = DateTimeOffset.UnixEpoch,
            DataStream = data,
        }, cancellationToken);

    /// <summary>
    /// Caps the final tar, entry headers and padding included: that is the size the executor counts when it reads the
    /// source for a build. <see cref="FinishAsync"/> throws what <paramref name="tooLarge"/> answers for a larger one.
    /// </summary>
    public void LimitTo(long maxBytes, Func<long, Exception> tooLarge) => (_maxBytes, _tooLarge) = (maxBytes, tooLarge);

    /// <summary>Writes the final tar to a temporary file, with <paramref name="strip"/> (a top folder and <c>/</c>) cut from every name.</summary>
    public async Task FinishAsync(string? strip, CancellationToken cancellationToken)
    {
        await _writer.DisposeAsync().ConfigureAwait(false);
        _staging.Position = 0;
        var (finalPath, final) = _files.CreateTemp("tar");
        _finalPath = finalPath;
        await using (final.ConfigureAwait(false))
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var hashing = new HashingWriteStream(final, hash);
            var reader = new TarReader(_staging, leaveOpen: true);
            await using (reader.ConfigureAwait(false))
            {
                var writer = new TarWriter(hashing, TarEntryFormat.Gnu, leaveOpen: true);
                await using (writer.ConfigureAwait(false))
                {
                    while (await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry)
                    {
                        var name = entry.Name.TrimEnd('/');
                        if (strip is not null)
                        {
                            if (name + "/" == strip)
                            {
                                continue;
                            }

                            name = name[strip.Length..];
                        }

                        var copy = new GnuTarEntry(entry.EntryType, entry.EntryType == TarEntryType.Directory ? name + "/" : name)
                        {
                            Mode = entry.Mode,
                            ModificationTime = DateTimeOffset.UnixEpoch,
                        };
                        if (entry.EntryType != TarEntryType.Directory)
                        {
                            copy.DataStream = entry.DataStream;
                        }

                        await writer.WriteEntryAsync(copy, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            Size = hashing.Written;
            Sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (Size > _maxBytes)
            {
                throw _tooLarge!(_maxBytes);
            }
        }
    }

    /// <summary>Moves the finished tar to the deployment's source path; after this, dispose leaves it.</summary>
    public void Place(Orvano.Wire.Ids.ProjectId projectId, Orvano.Wire.Ids.SiteId siteId, Orvano.Wire.Ids.SiteDeploymentId deploymentId)
    {
        _files.PlaceSource(_finalPath ?? throw new InvalidOperationException("Finish the tar first."), projectId, siteId, deploymentId);
        _finalPath = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _writer.DisposeAsync().ConfigureAwait(false);
        await _staging.DisposeAsync().ConfigureAwait(false);
        SiteFiles.TryDelete(_stagingPath);
        if (_finalPath is not null)
        {
            SiteFiles.TryDelete(_finalPath);
        }
    }

    private sealed class HashingWriteStream(Stream inner, IncrementalHash hash) : Stream
    {
        public long Written { get; private set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => Written;

        public override long Position { get => Written; set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            hash.AppendData(buffer);
            Written += buffer.Length;
            inner.Write(buffer);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            hash.AppendData(buffer.Span);
            Written += buffer.Length;
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
