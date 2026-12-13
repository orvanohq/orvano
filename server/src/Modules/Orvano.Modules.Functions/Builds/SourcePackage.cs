using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Functions.Builds;

/// <summary>The archive format a build's upload was found to be, from its first bytes (spec 0055, AC-6).</summary>
internal enum SourceFormat
{
    Zip,
    TarGz,

    /// <summary>Files sent as JSON to the inline deploy (spec 0060, AC-3); never sniffed from an upload.</summary>
    Inline,

    /// <summary>A folder of a commit's archive from GitHub (spec 0066, AC-9); never sniffed from an upload.</summary>
    GitHub,
}

/// <summary>The checked source: its format, the stored tar's size and SHA-256, and how many entries it holds.</summary>
internal sealed record PackedSource(SourceFormat Format, long Bytes, string Sha256, int Entries)
{
    public string FormatName => Format switch
    {
        SourceFormat.Zip => "zip",
        SourceFormat.TarGz => "tar_gz",
        SourceFormat.GitHub => "github",
        _ => "inline",
    };
}

/// <summary>The caps one unpack runs under.</summary>
internal sealed record SourceLimits(long MaxUploadBytes, long MaxSourceBytes, int MaxEntries);

/// <summary>The extra caps of a GitHub archive (spec 0066, AC-9): the whole archive's inflated bytes and entries, kept or not.</summary>
internal sealed record ArchiveLimits(long MaxInflatedBytes, int MaxArchiveEntries);

/// <summary>
/// Reads an uploaded zip or gzipped tar as a stream, checks every entry by spec 0053's source rules through the shared
/// <see cref="SourcePaths"/>, and writes a fresh plain tar (spec 0055, AC-6): paths relative to the function folder,
/// modes kept with setuid, setgid and sticky cleared and at most <c>0755</c>, no owners, no PAX records or extended
/// attributes. The format comes from the first bytes, never a declared type. Inflated bytes and the written tar's own
/// bytes count against <see cref="SourceLimits.MaxSourceBytes"/>, so a zip or gzip bomb stops at the cap. No path from
/// the archive ever names a file on disk: the output is a stream the caller placed.
/// </summary>
internal static class SourcePackage
{
    private const UnixFileMode MaxMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private const UnixFileMode RegularMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private const int UnixLinkType = 0xA000;

    private const int UnixTypeMask = 0xF000;

    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    /// <summary>
    /// Sniffs <paramref name="upload"/>, unpacks it and writes the checked tar to <paramref name="output"/>.
    /// <paramref name="scratchFolder"/> holds the zip's temporary copy (mode 600, deleted on every exit).
    /// </summary>
    /// <exception cref="SourceRefusedException">The archive breaks a rule.</exception>
    /// <exception cref="SourceTooLargeException">The upload or its unpacked tar is over a cap.</exception>
    public static async Task<PackedSource> PackAsync(Stream upload, Stream output, string scratchFolder, SourceLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(upload);
        ArgumentNullException.ThrowIfNull(limits);
        var sent = new CountingStream(upload, limits.MaxUploadBytes, SourceTooLargeException.Upload);
        var head = new byte[4];
        var got = await ReadAtLeastAsync(sent, head, cancellationToken).ConfigureAwait(false);
        var format = Sniff(head.AsSpan(0, got))
            ?? throw new SourceRefusedException("the upload is neither a zip nor a gzipped tar (its first bytes decide, never its declared type)");
        var body = new PrefixStream(head.AsMemory(0, got), sent);

        var hashed = new HashingStream(output, limits.MaxSourceBytes);
        Directory.CreateDirectory(scratchFolder);
        await using var builder = new TarBuilder(hashed, limits.MaxEntries, scratchFolder);
        try
        {
            if (format == SourceFormat.Zip)
            {
                await ReadZipAsync(body, builder, scratchFolder, limits, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await ReadTarGzAsync(body, builder, limits, cancellationToken).ConfigureAwait(false);
            }

            await builder.FinishAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SourcePathException e)
        {
            throw new SourceRefusedException(e.Message);
        }

        return new PackedSource(format, hashed.Written, hashed.Sha256(), builder.Count);
    }

    /// <summary>
    /// GitHub mode (spec 0066, AC-9): reads a commit's gzipped tar from <paramref name="archive"/>, which must hold exactly
    /// one top folder (<c>pax_global_header</c> entries are skipped), keeps only the entries under
    /// <c>&lt;top&gt;/&lt;folder&gt;/</c> (every entry for the root) with that prefix stripped, and writes them as
    /// <see cref="PackAsync"/> does, through the same entry checks. An entry outside the folder is counted against
    /// <see cref="ArchiveLimits.MaxArchiveEntries"/> and skipped with no other check; every inflated byte counts against
    /// <see cref="ArchiveLimits.MaxInflatedBytes"/>. A folder missing or holding no file is refused, naming the folder.
    /// </summary>
    /// <exception cref="SourceRefusedException">The archive breaks a rule.</exception>
    /// <exception cref="SourceTooLargeException">The archive or the kept tar is over a cap.</exception>
    public static async Task<PackedSource> PackGitHubAsync(Stream archive, Stream output, string scratchFolder, string folder, SourceLimits limits,
        ArchiveLimits archiveLimits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(archiveLimits);
        var hashed = new HashingStream(output, limits.MaxSourceBytes);
        Directory.CreateDirectory(scratchFolder);
        var kept = 0;
        await using (var builder = new TarBuilder(hashed, limits.MaxEntries, scratchFolder, stripSingleTop: false))
        {
            try
            {
                var gzip = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
                await using (gzip.ConfigureAwait(false))
                {
                    var inflated = new CountingStream(gzip, archiveLimits.MaxInflatedBytes, SourceTooLargeException.Inflated);
                    var reader = new TarReader(inflated, leaveOpen: true);
                    await using (reader.ConfigureAwait(false))
                    {
                        string? top = null;
                        var entries = 0;
                        var prefix = folder.Length == 0 ? null : folder + "/";
                        while (await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry)
                        {
                            if (++entries > archiveLimits.MaxArchiveEntries)
                            {
                                throw SourceTooLargeException.TooManyEntries(archiveLimits.MaxArchiveEntries);
                            }

                            if (entry.EntryType is TarEntryType.GlobalExtendedAttributes)
                            {
                                continue;
                            }

                            var name = entry.Name;
                            var slash = name.IndexOf('/', StringComparison.Ordinal);
                            var head = slash < 0 ? name : name[..slash];
                            if (head.Length == 0)
                            {
                                throw new SourceRefusedException("the archive has an entry with an absolute path");
                            }

                            top ??= head;
                            if (!string.Equals(head, top, StringComparison.Ordinal))
                            {
                                throw new SourceRefusedException("the archive has more than one top folder");
                            }

                            var rest = slash < 0 ? "" : name[(slash + 1)..];
                            if (prefix is not null)
                            {
                                if (!rest.StartsWith(prefix, StringComparison.Ordinal))
                                {
                                    // Outside the linked folder: counted above, skipped with no other check.
                                    continue;
                                }

                                rest = rest[prefix.Length..];
                            }

                            if (rest.Length == 0 || rest == "/")
                            {
                                // The top folder or the linked folder itself.
                                continue;
                            }

                            builder.CountEntry();
                            var mode = entry.Mode;
                            var time = Time(entry.ModificationTime);
                            switch (entry.EntryType)
                            {
                                case TarEntryType.Directory:
                                    builder.AddFolder(rest, mode, time);
                                    break;
                                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                                    await builder.AddFileAsync(rest, mode, time, entry.DataStream ?? Stream.Null, cancellationToken).ConfigureAwait(false);
                                    kept++;
                                    break;
                                case TarEntryType.SymbolicLink:
                                    await builder.AddLinkAsync(rest, entry.LinkName, time, cancellationToken).ConfigureAwait(false);
                                    break;
                                case TarEntryType.HardLink:
                                    throw new SourceRefusedException("the archive holds a hard link");
                                case TarEntryType.SparseFile:
                                    throw new SourceRefusedException("the archive holds a sparse file");
                                case TarEntryType.BlockDevice or TarEntryType.CharacterDevice:
                                    throw new SourceRefusedException("the archive holds a device");
                                case TarEntryType.Fifo:
                                    throw new SourceRefusedException("the archive holds a FIFO");
                                default:
                                    throw new SourceRefusedException($"the archive holds a {entry.EntryType} entry; only files, folders and symbolic links are allowed");
                            }
                        }
                    }

                    var trailing = new byte[64 * 1024];
                    int n;
                    while ((n = await inflated.ReadAsync(trailing, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        if (trailing.AsSpan(0, n).ContainsAnyExcept((byte)0))
                        {
                            throw new SourceRefusedException("the archive holds data after the end of the tar");
                        }
                    }
                }

                if (kept == 0)
                {
                    throw new SourceRefusedException(folder.Length == 0
                        ? "the commit holds no file"
                        : $"the folder {folder} is missing from the commit or holds no file");
                }

                await builder.FinishAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SourcePathException e)
            {
                throw new SourceRefusedException(e.Message);
            }
            catch (NotSupportedException)
            {
                throw new SourceRefusedException("the archive holds an entry type that is not allowed, such as a sparse file");
            }
            catch (Exception e) when (e is InvalidDataException or FormatException or EndOfStreamException or ArgumentException)
            {
                throw new SourceRefusedException("the archive is not a readable gzipped tar");
            }

            return new PackedSource(SourceFormat.GitHub, hashed.Written, hashed.Sha256(), builder.Count);
        }
    }

    /// <summary>The format the first bytes show, or null.</summary>
    public static SourceFormat? Sniff(ReadOnlySpan<byte> head) =>
        head.Length >= 4 && head[0] == (byte)'P' && head[1] == (byte)'K' && ((head[2] == 3 && head[3] == 4) || (head[2] == 5 && head[3] == 6))
            ? SourceFormat.Zip
            : head.Length >= 2 && head[0] == 0x1f && head[1] == 0x8b ? SourceFormat.TarGz : null;

    private static async Task<int> ReadAtLeastAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }

    private static async Task ReadZipAsync(Stream body, TarBuilder builder, string scratchFolder, SourceLimits limits, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(scratchFolder);
        var path = Path.Combine(scratchFolder, $"{Guid.NewGuid():N}.zip");
        try
        {
            await using var copy = new FileStream(path, ScratchFile());
            await body.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
            copy.Position = 0;

            ZipArchive zip;
            try
            {
                zip = new ZipArchive(copy, ZipArchiveMode.Read, leaveOpen: true);
            }
            catch (InvalidDataException)
            {
                throw new SourceRefusedException("the upload is not a readable zip");
            }

            using (zip)
            {
                // The budget for inflated bytes: never the declared sizes, only what comes out of each entry.
                var inflated = new Budget(limits.MaxSourceBytes);
                var headers = ZipDirectory.Read(copy);
                if (headers.Count != zip.Entries.Count)
                {
                    throw new SourceRefusedException("the zip's central directory does not match its entries");
                }

                for (var i = 0; i < headers.Count; i++)
                {
                    var entry = zip.Entries[i];
                    var header = headers[i];
                    builder.CountEntry();
                    if (entry.IsEncrypted || header.Encrypted)
                    {
                        throw new SourceRefusedException("a zip entry is encrypted");
                    }

                    if (header.Method is not (ZipDirectory.Stored or ZipDirectory.Deflate))
                    {
                        throw new SourceRefusedException("a zip entry uses a compression method other than stored or deflate");
                    }

                    var unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
                    if ((unixMode & UnixTypeMask) == UnixLinkType)
                    {
                        throw new SourceRefusedException("a zip entry is marked as a symbolic link; zip the folder without links, or upload a .tar.gz");
                    }

                    var name = entry.FullName;
                    if (name.EndsWith('/'))
                    {
                        if (entry.Length != 0)
                        {
                            throw new SourceRefusedException("a zip folder entry holds data");
                        }

                        builder.AddFolder(name, ModeOf(unixMode, folder: true), Time(entry.LastWriteTime));
                        continue;
                    }

                    try
                    {
                        await using var data = entry.Open();
                        var counted = new CountingStream(data, long.MaxValue, SourceTooLargeException.Unpacked, inflated);
                        await builder.AddFileAsync(name, ModeOf(unixMode, folder: false), Time(entry.LastWriteTime), counted, cancellationToken).ConfigureAwait(false);
                    }
                    catch (InvalidDataException)
                    {
                        throw new SourceRefusedException("a zip entry is damaged");
                    }
                }
            }
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // DeleteOnClose removed it already.
            }
        }
    }

    private static async Task ReadTarGzAsync(Stream body, TarBuilder builder, SourceLimits limits, CancellationToken cancellationToken)
    {
        var gzip = new GZipStream(body, CompressionMode.Decompress, leaveOpen: true);
        await using (gzip.ConfigureAwait(false))
        {
            var inflated = new CountingStream(gzip, limits.MaxSourceBytes, SourceTooLargeException.Unpacked);
            try
            {
                var reader = new TarReader(inflated, leaveOpen: true);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry)
                    {
                        builder.CountEntry();
                        var mode = entry.Mode;
                        var time = Time(entry.ModificationTime);
                        switch (entry.EntryType)
                        {
                            case TarEntryType.Directory:
                                builder.AddFolder(entry.Name, mode, time);
                                break;
                            case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                                await builder.AddFileAsync(entry.Name, mode, time, entry.DataStream ?? Stream.Null, cancellationToken).ConfigureAwait(false);
                                break;
                            case TarEntryType.SymbolicLink:
                                await builder.AddLinkAsync(entry.Name, entry.LinkName, time, cancellationToken).ConfigureAwait(false);
                                break;
                            case TarEntryType.HardLink:
                                throw new SourceRefusedException("the archive holds a hard link");
                            case TarEntryType.SparseFile:
                                throw new SourceRefusedException("the archive holds a sparse file");
                            case TarEntryType.BlockDevice or TarEntryType.CharacterDevice:
                                throw new SourceRefusedException("the archive holds a device");
                            case TarEntryType.Fifo:
                                throw new SourceRefusedException("the archive holds a FIFO");
                            default:
                                throw new SourceRefusedException($"the archive holds a {entry.EntryType} entry; only files, folders and symbolic links are allowed");
                        }
                    }
                }

                // Data after the end blocks is read and counted, and refused unless it is all zero.
                var rest = new byte[64 * 1024];
                int n;
                while ((n = await inflated.ReadAsync(rest, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (rest.AsSpan(0, n).ContainsAnyExcept((byte)0))
                    {
                        throw new SourceRefusedException("the archive holds data after the end of the tar");
                    }
                }
            }
            catch (NotSupportedException)
            {
                // TarReader refuses some entry types itself (a GNU sparse file among them) before we see the entry.
                throw new SourceRefusedException("the archive holds an entry type that is not allowed, such as a sparse file");
            }
            catch (Exception e) when (e is InvalidDataException or FormatException or EndOfStreamException or ArgumentException)
            {
                throw new SourceRefusedException("the upload is not a readable gzipped tar");
            }
        }
    }

    /// <summary>A new private scratch file (mode 600) deleted when it closes.</summary>
    private static FileStreamOptions ScratchFile()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return options;
    }

    private static UnixFileMode ModeOf(int unixMode, bool folder)
    {
        var permissions = (UnixFileMode)(unixMode & 0x1FF);
        return permissions == UnixFileMode.None ? (folder ? MaxMode : RegularMode) : permissions;
    }

    private static DateTimeOffset Time(DateTimeOffset time) => time < Epoch ? Epoch : time;

    /// <summary>A byte budget several streams draw on.</summary>
    private sealed class Budget(long max)
    {
        private long _used;

        public void Take(long n, Func<SourceTooLargeException> fail)
        {
            _used += n;
            if (_used > max)
            {
                throw fail();
            }
        }
    }

    /// <summary>
    /// Writes the checked tar: drops <c>__MACOSX/</c> and <c>.DS_Store</c>, writes each entry's implied folders, and
    /// when the root ends up with no file and exactly one folder, writes the whole tar again with that folder as the root.
    /// </summary>
    private sealed class TarBuilder : IAsyncDisposable
    {
        private readonly HashingStream _final;
        private readonly int _maxEntries;
        private readonly SourcePaths _paths;
        private readonly HashSet<string> _topFolders = new(StringComparer.Ordinal);
        private readonly string _staging;
        private readonly FileStream _stage;
        private readonly TarWriter _writer;
        private readonly string _scratch;
        private readonly bool _stripSingleTop;
        private bool _rootHasFile;

        public TarBuilder(HashingStream final, int maxEntries, string scratch, bool stripSingleTop = true)
        {
            _stripSingleTop = stripSingleTop;
            _scratch = scratch;
            _final = final;
            _maxEntries = maxEntries;
            _paths = new SourcePaths(maxEntries);

            // The first pass goes to a private temporary file, since only the end of the archive says whether its single
            // top folder is stripped; the second pass writes the final tar through the hashing stream.
            _staging = Path.Combine(scratch, $"{Guid.NewGuid():N}.tar");
            _stage = new FileStream(_staging, ScratchFile());
            _writer = new TarWriter(new CountingStream(_stage, final.Max, SourceTooLargeException.Unpacked, write: true), TarEntryFormat.Gnu, leaveOpen: true);
        }

        public int Count => _paths.Count;

        public void CountEntry() => _paths.CountEntry();

        public void AddFolder(string name, UnixFileMode mode, DateTimeOffset time)
        {
            if (Clean(name) is not { } path)
            {
                return;
            }

            var (parents, isNew) = _paths.AddFolder(path);
            WriteFolders(parents);
            if (isNew)
            {
                Track(path, folder: true);
                _writer.WriteEntry(Folder(path, mode, time));
            }
        }

        public async Task AddFileAsync(string name, UnixFileMode mode, DateTimeOffset time, Stream data, CancellationToken cancellationToken)
        {
            if (Clean(name) is not { } path)
            {
                await data.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
                return;
            }

            WriteFolders(_paths.AddFile(path));
            Track(path, folder: false);

            // A tar entry needs its length first, so the data goes through a buffer file when its stream cannot say.
            if (data.CanSeek)
            {
                await _writer.WriteEntryAsync(new GnuTarEntry(TarEntryType.RegularFile, path) { Mode = mode & MaxMode, ModificationTime = time, DataStream = data },
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            await using var buffer = new FileStream(Path.Combine(_scratch, $"{Guid.NewGuid():N}.entry"), ScratchFile());
            await data.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            buffer.Position = 0;
            await _writer.WriteEntryAsync(new GnuTarEntry(TarEntryType.RegularFile, path) { Mode = mode & MaxMode, ModificationTime = time, DataStream = buffer },
                cancellationToken).ConfigureAwait(false);
        }

        public async Task AddLinkAsync(string name, string target, DateTimeOffset time, CancellationToken cancellationToken)
        {
            if (Clean(name) is not { } path)
            {
                return;
            }

            WriteFolders(_paths.AddLink(path, target));
            Track(path, folder: false);
            await _writer.WriteEntryAsync(new GnuTarEntry(TarEntryType.SymbolicLink, path) { Mode = MaxMode, ModificationTime = time, LinkName = target },
                cancellationToken).ConfigureAwait(false);
        }

        public async Task FinishAsync(CancellationToken cancellationToken)
        {
            _paths.Finish();
            await _writer.DisposeAsync().ConfigureAwait(false);
            var strip = _stripSingleTop && !_rootHasFile && _topFolders.Count == 1 ? _topFolders.First() + "/" : null;
            _stage.Position = 0;
            await CopyAsync(strip, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            await _writer.DisposeAsync().ConfigureAwait(false);
            await _stage.DisposeAsync().ConfigureAwait(false);
        }

        /// <summary>The second pass: the staged entries, with the single top folder stripped when <paramref name="strip"/> names it.</summary>
        private async Task CopyAsync(string? strip, CancellationToken cancellationToken)
        {
            var paths = new SourcePaths(_maxEntries);
            var reader = new TarReader(_stage, leaveOpen: true);
            await using (reader.ConfigureAwait(false))
            {
                var writer = new TarWriter(_final, TarEntryFormat.Gnu, leaveOpen: true);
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
                            ModificationTime = entry.ModificationTime,
                        };
                        switch (entry.EntryType)
                        {
                            case TarEntryType.Directory:
                                paths.AddFolder(name);
                                break;
                            case TarEntryType.SymbolicLink:
                                // A link that stayed inside the archive may leave the stripped folder: checked again.
                                paths.AddLink(name, entry.LinkName);
                                copy.LinkName = entry.LinkName;
                                break;
                            default:
                                paths.AddFile(name);
                                copy.DataStream = entry.DataStream;
                                break;
                        }

                        await writer.WriteEntryAsync(copy, cancellationToken).ConfigureAwait(false);
                    }

                    paths.Finish();
                }
            }
        }

        private void WriteFolders(IReadOnlyList<string> parents)
        {
            foreach (var parent in parents)
            {
                Track(parent, folder: true);
                _writer.WriteEntry(Folder(parent, MaxMode, Epoch));
            }
        }

        private void Track(string path, bool folder)
        {
            var slash = path.IndexOf('/', StringComparison.Ordinal);
            if (slash < 0)
            {
                if (folder)
                {
                    _topFolders.Add(path);
                }
                else
                {
                    _rootHasFile = true;
                }
            }
        }

        private static GnuTarEntry Folder(string path, UnixFileMode mode, DateTimeOffset time) =>
            new(TarEntryType.Directory, path + "/") { Mode = (mode & MaxMode) | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, ModificationTime = time };

        /// <summary>The clean path, or null for an entry that is dropped (<c>__MACOSX/</c>, <c>.DS_Store</c>, the root itself).</summary>
        private static string? Clean(string name)
        {
            var path = SourcePaths.Clean(name)
                ?? throw new SourceRefusedException("an entry has an absolute path, a .. or . segment, an empty segment, a backslash or control character, or a path over 1024 bytes");
            if (path.Length == 0 || path == "__MACOSX" || path.StartsWith("__MACOSX/", StringComparison.Ordinal)
                || path == ".DS_Store" || path.EndsWith("/.DS_Store", StringComparison.Ordinal))
            {
                return null;
            }

            return path;
        }
    }

    /// <summary>Counts bytes read (or written) and stops past the cap or a shared budget.</summary>
    private sealed class CountingStream(Stream inner, long max, Func<SourceTooLargeException> fail, Budget? budget = null, bool write = false) : Stream
    {
        private long _count;

        public override bool CanRead => !write;
        public override bool CanSeek => false;
        public override bool CanWrite => write;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _count; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count)
        {
            Count(count);
            inner.Write(buffer, offset, count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Count(buffer.Length);
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private int Count(int n)
        {
            _count += n;
            budget?.Take(n, fail);
            if (_count > max)
            {
                throw fail();
            }

            return n;
        }
    }

    /// <summary>The sniffed bytes followed by the rest of the stream.</summary>
    private sealed class PrefixStream(ReadOnlyMemory<byte> prefix, Stream rest) : Stream
    {
        private ReadOnlyMemory<byte> _prefix = prefix;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_prefix.Length > 0)
            {
                var n = Math.Min(buffer.Length, _prefix.Length);
                _prefix.Span[..n].CopyTo(buffer);
                _prefix = _prefix[n..];
                return n;
            }

            return rest.Read(buffer);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_prefix.Length > 0)
            {
                return ValueTask.FromResult(Read(buffer.Span));
            }

            return rest.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}

/// <summary>
/// Reads the compression method and encryption flag of each zip entry from the central directory, in its order (the
/// order <see cref="ZipArchive.Entries"/> keeps), since <see cref="ZipArchiveEntry"/> does not say which method an entry uses.
/// </summary>
internal static class ZipDirectory
{
    public const int Stored = 0;

    public const int Deflate = 8;

    private const uint EndSignature = 0x06054b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const uint Zip64EndSignature = 0x06064b50;
    private const uint EntrySignature = 0x02014b50;

    public readonly record struct Header(int Method, bool Encrypted);

    public static IReadOnlyList<Header> Read(Stream zip)
    {
        ArgumentNullException.ThrowIfNull(zip);
        var length = zip.Length;
        var tailLength = (int)Math.Min(length, 22 + 65535);
        var tail = new byte[tailLength];
        zip.Position = length - tailLength;
        zip.ReadExactly(tail);
        var end = -1;
        for (var i = tailLength - 22; i >= 0; i--)
        {
            if (U32(tail, i) == EndSignature)
            {
                end = i;
                break;
            }
        }

        if (end < 0)
        {
            throw new SourceRefusedException("the upload is not a readable zip");
        }

        long count = U16(tail, end + 10);
        long offset = U32(tail, end + 16);
        if (count == 0xFFFF || offset == 0xFFFFFFFF)
        {
            var locator = length - tailLength + end - 20;
            if (locator < 0)
            {
                throw new SourceRefusedException("the upload is not a readable zip");
            }

            var buffer = new byte[56];
            zip.Position = locator;
            zip.ReadExactly(buffer.AsSpan(0, 20));
            if (U32(buffer, 0) != Zip64LocatorSignature)
            {
                throw new SourceRefusedException("the upload is not a readable zip");
            }

            var record = (long)U64(buffer, 8);
            if (record < 0 || record > length - 56)
            {
                throw new SourceRefusedException("the upload is not a readable zip");
            }

            zip.Position = record;
            zip.ReadExactly(buffer);
            if (U32(buffer, 0) != Zip64EndSignature)
            {
                throw new SourceRefusedException("the upload is not a readable zip");
            }

            count = (long)U64(buffer, 32);
            offset = (long)U64(buffer, 48);
        }

        if (offset < 0 || offset > length || count > 1_000_000)
        {
            throw new SourceRefusedException("the upload is not a readable zip");
        }

        var headers = new List<Header>((int)count);
        var fixedPart = new byte[46];
        zip.Position = offset;
        for (var n = 0; n < count; n++)
        {
            if (zip.Position + 46 > length)
            {
                throw new SourceRefusedException("the upload is not a readable zip");
            }

            zip.ReadExactly(fixedPart);
            if (U32(fixedPart, 0) != EntrySignature)
            {
                throw new SourceRefusedException("the upload is not a readable zip");
            }

            var flags = U16(fixedPart, 8);
            headers.Add(new Header(U16(fixedPart, 10), (flags & 1) != 0));
            zip.Position += U16(fixedPart, 28) + U16(fixedPart, 30) + U16(fixedPart, 32);
        }

        zip.Position = 0;
        return headers;
    }

    private static int U16(byte[] b, int i) => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i));

    private static uint U32(byte[] b, int i) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(i));

    private static ulong U64(byte[] b, int i) => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(i));
}

/// <summary>Writes the final tar, counting its bytes against the cap and hashing them.</summary>
internal sealed class HashingStream(Stream inner, long max) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public long Max => max;

    public long Written { get; private set; }

    public string Sha256() => Convert.ToHexStringLower(_hash.GetHashAndReset());

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => Written;
    public override long Position { get => Written; set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Take(buffer.Length);
        _hash.AppendData(buffer);
        inner.Write(buffer);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Take(buffer.Length);
        _hash.AppendData(buffer.Span);
        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Take(int n)
    {
        Written += n;
        if (Written > max)
        {
            throw SourceTooLargeException.Unpacked();
        }
    }
}

/// <summary>The upload breaks a source rule; answers <c>422</c> <c>function_build.source_invalid</c> with the rule.</summary>
internal sealed class SourceRefusedException(string rule) : Exception(rule);

/// <summary>The upload or its unpacked tar is over a cap; answers <c>413</c> <c>function_build.source_too_large</c>.</summary>
internal sealed class SourceTooLargeException(string message, bool unpacked) : Exception(message)
{
    public bool IsUnpacked { get; } = unpacked;

    public static SourceTooLargeException Upload() =>
        new("The upload is larger than Functions:Builds:MaxUploadMb.", unpacked: false);

    public static SourceTooLargeException Unpacked() =>
        new("Unpacked, the source is larger than Functions:Builds:MaxSourceMb.", unpacked: true);

    /// <summary>A GitHub archive past <c>Functions:GitHub:MaxArchiveInflatedMb</c> once inflated (spec 0066, AC-9).</summary>
    public static SourceTooLargeException Inflated() =>
        new("Inflated, the commit's archive is larger than Functions:GitHub:MaxArchiveInflatedMb.", unpacked: true);

    /// <summary>A GitHub archive with more entries than <c>Functions:GitHub:MaxArchiveEntries</c> (spec 0066, AC-9).</summary>
    public static SourceTooLargeException TooManyEntries(int max) =>
        new(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"The commit's archive holds more than {max} entries (Functions:GitHub:MaxArchiveEntries)."), unpacked: true);
}
