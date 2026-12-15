using System.Formats.Tar;
using Orvano.Contracts;

namespace Orvano.Modules.Backups.Engine;

/// <summary>
/// Writes one backed up folder as a PAX tar (spec 0092, AC-2): regular files and folders only, paths relative to the
/// folder with <c>/</c>, no link followed, the first level <see cref="IBackedUpRoot.Excluded"/> names left out. Each file
/// is read for exactly its size at open: committed files never change (every module writes under <c>tmp/</c> and moves
/// into place), so a file that is gone before it opens is left out, and one that shrinks while read is padded with zeros;
/// both are counted as skipped and never fail the backup.
/// </summary>
internal static class FolderArchive
{
    /// <summary>Whether the folder holds anything to archive.</summary>
    public static bool HasContent(IBackedUpRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (!Directory.Exists(root.Path))
        {
            return false;
        }

        // At least one regular file outside the excluded folders, found without following a link: startup makes
        // empty folders (projects/), which are not worth an archive.
        var pending = new Stack<DirectoryInfo>();
        foreach (var entry in new DirectoryInfo(root.Path).EnumerateFileSystemInfos())
        {
            if (root.Excluded.Contains(entry.Name, StringComparer.Ordinal) || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            if (entry is FileInfo)
            {
                return true;
            }

            pending.Push((DirectoryInfo)entry);
        }

        while (pending.TryPop(out var folder))
        {
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                if (entry is FileInfo)
                {
                    return true;
                }

                pending.Push((DirectoryInfo)entry);
            }
        }

        return false;
    }

    /// <summary>Writes the archive into <paramref name="output"/> (left open) and answers how many files were skipped.</summary>
    public static async Task<long> WriteAsync(IBackedUpRoot root, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        long skipped = 0;
        var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true);
        await using (writer.ConfigureAwait(false))
        {
            var pending = new Stack<(DirectoryInfo Folder, string Relative)>();
            pending.Push((new DirectoryInfo(root.Path), ""));
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (folder, relative) = pending.Pop();
                IEnumerable<FileSystemInfo> entries;
                try
                {
                    entries = [.. folder.EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal)];
                }
                catch (DirectoryNotFoundException)
                {
                    skipped++;
                    continue;
                }

                foreach (var entry in entries)
                {
                    if (relative.Length == 0 && root.Excluded.Contains(entry.Name, StringComparer.Ordinal))
                    {
                        continue;
                    }

                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        continue;
                    }

                    var name = relative.Length == 0 ? entry.Name : $"{relative}/{entry.Name}";
                    if (entry is DirectoryInfo directory)
                    {
                        await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, name + "/")
                        {
                            Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                            ModificationTime = directory.LastWriteTimeUtc,
                        }, cancellationToken).ConfigureAwait(false);
                        pending.Push((directory, name));
                    }
                    else if (entry is FileInfo file)
                    {
                        if (!await WriteFileAsync(writer, file, name, cancellationToken).ConfigureAwait(false))
                        {
                            skipped++;
                        }
                    }
                }
            }
        }

        return skipped;
    }

    // False when the file was gone or shrank; a gone file writes no entry.
    private static async Task<bool> WriteFileAsync(TarWriter writer, FileInfo file, string name, CancellationToken cancellationToken)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(file.FullName, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                BufferSize = 0,
            });
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }

        await using (stream.ConfigureAwait(false))
        {
            var exact = new ExactLengthStream(stream, stream.Length);
            await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name)
            {
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                ModificationTime = file.LastWriteTimeUtc,
                DataStream = exact,
            }, cancellationToken).ConfigureAwait(false);
            return !exact.Padded;
        }
    }

    /// <summary>Reads exactly <c>length</c> bytes from <c>inner</c>: stops at the length, pads with zeros past an early end.</summary>
    private sealed class ExactLengthStream(Stream inner, long length) : Stream
    {
        private long _position;

        public bool Padded { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => length;

        public override long Position { get => _position; set => Seek(value, SeekOrigin.Begin); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var want = (int)Math.Min(buffer.Length, length - _position);
            if (want <= 0)
            {
                return 0;
            }

            var read = Padded ? 0 : inner.Read(buffer[..want]);
            if (read == 0)
            {
                Padded = true;
                buffer[..want].Clear();
                read = want;
            }

            _position += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var want = (int)Math.Min(buffer.Length, length - _position);
            if (want <= 0)
            {
                return 0;
            }

            var read = Padded ? 0 : await inner.ReadAsync(buffer[..want], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                Padded = true;
                buffer.Span[..want].Clear();
                read = want;
            }

            _position += read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        // The tar writer reads Length and Position of a seekable data stream; it never moves it, so only the current position is allowed.
        public override long Seek(long offset, SeekOrigin origin) =>
            (origin == SeekOrigin.Begin && offset == _position) || (origin == SeekOrigin.Current && offset == 0) ? _position : throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
