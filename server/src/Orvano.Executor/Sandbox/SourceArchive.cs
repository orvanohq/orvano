using System.Formats.Tar;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Sandbox;

/// <summary>
/// Checks a build's source tar and writes it again as a new tar before Docker sees it (spec 0053, AC-5): only regular
/// files, folders and relative symbolic links that stay inside the workspace, each as a fresh entry under
/// <c>workspace/</c> owned by 10001 with no setuid, setgid or sticky bit and nothing but its name, mode, size, link
/// target and time. PAX records, extended attributes and owner names never reach the output.
/// </summary>
internal static class SourceArchive
{
    public const int Owner = 10001;
    private const string Root = "workspace";
    private const UnixFileMode MaxMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    /// <summary>Reads <paramref name="source"/> and writes the checked tar to <paramref name="output"/>.</summary>
    /// <exception cref="SourceInvalidException">The archive breaks a rule.</exception>
    /// <exception cref="SourceTooLargeException">The archive is larger than <paramref name="maxBytes"/>.</exception>
    public static async Task<int> RewriteAsync(Stream source, Stream output, long maxBytes, int maxEntries, CancellationToken ct)
    {
        var counted = new CappedStream(source, maxBytes);
        var paths = new SourcePaths(maxEntries);

        await using var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true);
        await WriteDirectoryAsync(writer, Root, DateTimeOffset.UtcNow, ct);

        try
        {
            await using var reader = new TarReader(counted, leaveOpen: true);
            while (await reader.GetNextEntryAsync(copyData: false, ct) is { } entry)
            {
                paths.CountEntry();
                var path = Clean(entry.Name)
                    ?? throw new SourceInvalidException("an entry has an absolute path, a .. segment, an empty segment, a backslash or control character, or a path over 1024 bytes");

                var time = entry.ModificationTime < DateTimeOffset.UnixEpoch ? DateTimeOffset.UnixEpoch : entry.ModificationTime;
                switch (entry.EntryType)
                {
                    case TarEntryType.Directory:
                        var (folderParents, isNew) = paths.AddFolder(path);
                        await ParentsAsync(writer, folderParents, ct);
                        if (isNew)
                        {
                            await WriteDirectoryAsync(writer, $"{Root}/{path}", time, ct, entry.Mode & MaxMode);
                        }

                        break;

                    case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                        await ParentsAsync(writer, paths.AddFile(path), ct);
                        var file = new PaxTarEntry(TarEntryType.RegularFile, $"{Root}/{path}")
                        {
                            Mode = entry.Mode & MaxMode,
                            Uid = Owner,
                            Gid = Owner,
                            ModificationTime = time,
                            DataStream = entry.DataStream,
                        };
                        await writer.WriteEntryAsync(file, ct);
                        break;

                    case TarEntryType.SymbolicLink:
                        await ParentsAsync(writer, paths.AddLink(path, entry.LinkName), ct);
                        await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.SymbolicLink, $"{Root}/{path}")
                        {
                            Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                   | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
                            Uid = Owner,
                            Gid = Owner,
                            ModificationTime = time,
                            LinkName = entry.LinkName,
                        }, ct);
                        break;

                    default:
                        throw new SourceInvalidException($"the archive holds a {entry.EntryType} entry; only files, folders and symbolic links are allowed");
                }
            }

            paths.Finish();
        }
        catch (SourcePathException e)
        {
            throw new SourceInvalidException(e.Message);
        }
        catch (Exception e) when (e is InvalidDataException or FormatException or ArgumentException or EndOfStreamException)
        {
            if (counted.Exceeded)
            {
                throw new SourceTooLargeException();
            }

            throw new SourceInvalidException("the body is not a valid tar archive");
        }

        return paths.Count;
    }

    /// <summary>The path inside the workspace with no leading <c>./</c> and no trailing <c>/</c>, or null when it breaks a rule.</summary>
    public static string? Clean(string name) => SourcePaths.Clean(name);

    /// <summary>Writes a folder entry, owned by 10001, for every parent an entry implied.</summary>
    private static async Task ParentsAsync(TarWriter writer, IReadOnlyList<string> parents, CancellationToken ct)
    {
        foreach (var parent in parents)
        {
            await WriteDirectoryAsync(writer, $"{Root}/{parent}", DateTimeOffset.UtcNow, ct);
        }
    }

    private static Task WriteDirectoryAsync(TarWriter writer, string name, DateTimeOffset time, CancellationToken ct, UnixFileMode? mode = null) =>
        writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, name + "/")
        {
            Mode = (mode ?? MaxMode) | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            Uid = Owner,
            Gid = Owner,
            ModificationTime = time,
        }, ct);

    /// <summary>Counts the bytes read and stops past the cap.</summary>
    private sealed class CappedStream(Stream inner, long max) : Stream
    {
        private long _read;

        public bool Exceeded { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer, cancellationToken));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private int Count(int n)
        {
            _read += n;
            if (_read > max)
            {
                Exceeded = true;
                throw new SourceTooLargeException();
            }

            return n;
        }
    }
}

/// <summary>The source breaks an archive rule; answers <c>422</c> <c>sandbox.source_invalid</c>.</summary>
internal sealed class SourceInvalidException(string reason) : Exception(reason);

/// <summary>The source is over the cap; answers <c>413</c> <c>sandbox.source_too_large</c>.</summary>
internal sealed class SourceTooLargeException() : Exception("the source archive is larger than the cap");
