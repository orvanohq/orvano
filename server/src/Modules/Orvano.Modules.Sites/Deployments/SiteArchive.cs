using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Orvano.Infrastructure.Archives;
using Orvano.Modules.Sites.Files;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Sites.Deployments;

/// <summary>An archive rule the upload broke (<c>422</c> <c>site_deployment.archive_invalid</c>).</summary>
internal sealed class SiteArchiveRefusedException(string rule) : Exception(rule);

/// <summary>A size cap the upload passed (<c>413</c> <c>site_deployment.archive_too_large</c>), naming the setting.</summary>
internal sealed class SiteArchiveTooLargeException(string message) : Exception(message);

/// <summary>The project's stored byte quota (<c>409</c> <c>site.storage_limit_reached</c>).</summary>
internal sealed class SiteStorageFullException(string message) : Exception(message);

/// <summary>One file of a read archive: its final path (after the top folder strip), digest and size.</summary>
internal sealed record ArchiveFile(string Path, byte[] Sha256, long Size);

/// <summary>The caps one upload reads under (spec 0076, AC-4 and AC-5; spec 0082, AC-2 for a source upload).</summary>
internal sealed record ArchiveLimits(long MaxUploadBytes, long MaxSiteBytes, int MaxFiles, long MaxStoredBytesPerProject,
    string SiteBytesSetting = "Sites:Uploads:MaxSiteMb", string FilesSetting = "Sites:Uploads:MaxFiles");

/// <summary>
/// Reads one deployment upload (spec 0076, AC-5 and AC-7) with the rules of <c>SourcePackage</c>: sniff the format, copy a
/// zip to a private scratch file and match its central directory, read a tar through gzip; check every path with the
/// shared <see cref="SourcePaths"/>; keep only regular files and folders; drop <c>__MACOSX/</c>, <c>.DS_Store</c> and the
/// AppleDouble <c>._*</c> files macOS <c>tar</c> writes beside each file;
/// strip a single top folder; refuse <c>__orvano/</c>. Each file streams to <c>tmp/</c> while it is hashed and counted,
/// then moves into place as a blob unless the site holds that digest already. Every new blob passes the project's stored
/// byte quota as it is written. A dry run hashes and counts but keeps nothing. On failure the caller calls
/// <see cref="DeleteFresh"/> before it releases the site's file lock.
/// In source mode (spec 0082, AC-2: a <c>nextjs</c> upload, <paramref name="source"/> set) the same rules apply but no
/// blob is written: every folder and file goes into <paramref name="source"/>, file modes kept, and the root must hold
/// <c>package.json</c>; the caller then finishes the tar with <see cref="Strip"/>, which refuses one over the site cap.
/// In GitHub mode (spec 0087, AC-7, <see cref="ReadGitHubAsync"/>) the input is a commit's archive: one gzip tar with
/// exactly one top folder, read only below the linked folder, which becomes the root (nothing is stripped again).
/// </summary>
internal sealed class SiteArchive(SiteFiles files, ProjectId projectId, SiteId siteId, IReadOnlySet<string> knownBlobs, long storedBefore,
    ArchiveLimits limits, bool dryRun, SourceTar? source = null)
{
    private const UnixFileMode ZipDefaultMode = SourceTar.FileMode;

    private const int UnixLinkType = 0xA000;
    private const int UnixTypeMask = 0xF000;
    private const string ReservedFolder = "__orvano";

    private readonly SourcePaths _paths = new(int.MaxValue);
    private readonly List<ArchiveFile> _files = [];
    private readonly HashSet<string> _stored = new(StringComparer.Ordinal);
    private readonly List<byte[]> _fresh = [];
    private readonly HashSet<string> _topFolders = new(StringComparer.Ordinal);
    private bool _rootHasFile;
    private bool _noStrip;
    private int _entries;
    private long _inflated;

    /// <summary>The format: <c>zip</c> or <c>tar_gz</c>.</summary>
    public string Format { get; private set; } = "";

    /// <summary>The single top folder and its <c>/</c> that every path loses, or null; set when the read ends.</summary>
    public string? Strip { get; private set; }

    /// <summary>The bytes of the blobs this upload adds to the site (written, or that a dry run would write).</summary>
    public long NewBytes { get; private set; }

    /// <summary>The digests of the blobs this upload added, for the new <c>sites.blobs</c> rows.</summary>
    public IReadOnlyList<(byte[] Sha256, long Size)> NewBlobs => _newBlobs;

    private readonly List<(byte[] Sha256, long Size)> _newBlobs = [];

    /// <summary>Reads the whole upload and answers the deployment's files in ordinal path order.</summary>
    public async Task<IReadOnlyList<ArchiveFile>> ReadAsync(Stream upload, CancellationToken cancellationToken)
    {
        var sent = new CappedReadStream(upload, limits.MaxUploadBytes,
            () => new SiteArchiveTooLargeException($"The upload is over {limits.MaxUploadBytes / SiteUploadOptions.Mib} MiB (Sites:Uploads:MaxUploadMb)."));
        var head = new byte[4];
        var got = await sent.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        var body = new PrefixedReadStream(head.AsMemory(0, got), sent);
        if (got >= 4 && head[0] == 'P' && head[1] == 'K' && ((head[2] == 3 && head[3] == 4) || (head[2] == 5 && head[3] == 6)))
        {
            Format = "zip";
            await ReadZipAsync(body, cancellationToken).ConfigureAwait(false);
        }
        else if (got >= 2 && head[0] == 0x1f && head[1] == 0x8b)
        {
            Format = "tar_gz";
            await ReadTarGzAsync(body, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            throw new SiteArchiveRefusedException("The archive is neither a zip nor a gzipped tar (its first bytes decide, never its declared type).");
        }

        return Finish();
    }

    /// <summary>
    /// GitHub mode (spec 0087, AC-7): reads a commit's archive (GitHub's tarball, one top folder), keeping only the entries
    /// under <paramref name="folder"/> (empty for the repository root), with that prefix and the top folder removed. Every
    /// entry counts against <paramref name="maxEntries"/> and every inflated byte against <paramref name="maxInflated"/>;
    /// kept entries pass every rule of an upload, and their bytes count against the limits' site cap.
    /// </summary>
    public async Task<IReadOnlyList<ArchiveFile>> ReadGitHubAsync(Stream archive, string folder, long maxInflated, int maxEntries,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(folder);
        Format = "tar_gz";
        _noStrip = true;
        var where = folder.Length == 0 ? "the repository root" : folder;
        var gzip = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
        await using (gzip.ConfigureAwait(false))
        {
            var inflated = new CappedReadStream(gzip, maxInflated,
                () => new SiteArchiveTooLargeException($"The commit's archive is over {maxInflated / SiteUploadOptions.Mib} MiB unpacked (Sites:GitHub:MaxArchiveInflatedMb)."));
            try
            {
                var reader = new SourceTarReader(inflated);
                await using (reader.ConfigureAwait(false))
                {
                    string? top = null;
                    var entries = 0;
                    var prefix = folder.Length == 0 ? null : folder + "/";
                    while (await reader.GetNextEntryAsync(cancellationToken).ConfigureAwait(false) is { } entry)
                    {
                        if (++entries > maxEntries)
                        {
                            throw new SiteArchiveTooLargeException($"The commit's archive has more than {maxEntries} entries (Sites:GitHub:MaxArchiveEntries).");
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
                            throw new SiteArchiveRefusedException("The commit's archive has an entry with an absolute path.");
                        }

                        top ??= head;
                        if (!string.Equals(head, top, StringComparison.Ordinal))
                        {
                            throw new SiteArchiveRefusedException("The commit's archive has more than one top folder.");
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
                            continue;
                        }

                        switch (entry.EntryType)
                        {
                            case TarEntryType.Directory:
                                CountEntry();
                                AddFolder(rest);
                                break;
                            case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                                CountEntry();
                                await AddFileAsync(rest, entry.DataStream ?? Stream.Null, countInflated: true, entry.Mode, cancellationToken).ConfigureAwait(false);
                                break;
                            case TarEntryType.SymbolicLink:
                                throw new SiteArchiveRefusedException($"The folder {where} holds a symbolic link; only files and folders are allowed.");
                            case TarEntryType.HardLink:
                                throw new SiteArchiveRefusedException($"The folder {where} holds a hard link; only files and folders are allowed.");
                            default:
                                throw new SiteArchiveRefusedException($"The folder {where} holds a {entry.EntryType} entry; only files and folders are allowed.");
                        }
                    }
                }

                var tail = new byte[64 * 1024];
                int n;
                while ((n = await inflated.ReadAsync(tail, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (tail.AsSpan(0, n).ContainsAnyExcept((byte)0))
                    {
                        throw new SiteArchiveRefusedException("The commit's archive holds data after the end of the tar.");
                    }
                }
            }
            catch (NotSupportedException)
            {
                throw new SiteArchiveRefusedException("The commit's archive holds an entry type that is not allowed, such as a sparse file.");
            }
            catch (Exception e) when (e is InvalidDataException or FormatException or EndOfStreamException or ArgumentException)
            {
                throw new SiteArchiveRefusedException("The commit's archive is not a readable gzipped tar.");
            }
        }

        if (_files.Count == 0)
        {
            throw new SiteArchiveRefusedException($"The commit holds no file in {where}.");
        }

        return Finish();
    }

    /// <summary>Deletes the blobs this upload wrote fresh (no row of the site named them when it started).</summary>
    public void DeleteFresh()
    {
        foreach (var sha in _fresh)
        {
            files.DeleteBlob(projectId, siteId, sha);
        }

        _fresh.Clear();
    }

    /// <summary>
    /// Keeps the fresh blobs after a commit that may have gone through, so <see cref="DeleteFresh"/> leaves them; the sweep
    /// removes those no row names.
    /// </summary>
    public void KeepFresh() => _fresh.Clear();

    private List<ArchiveFile> Finish()
    {
        try
        {
            _paths.Finish();
        }
        catch (SourcePathException e)
        {
            throw Refused(e.Message);
        }

        if (_files.Count == 0)
        {
            throw new SiteArchiveRefusedException("The archive holds no file.");
        }

        var strip = !_noStrip && !_rootHasFile && _topFolders.Count == 1 ? _topFolders.First() + "/" : null;
        Strip = strip;
        var result = new List<ArchiveFile>(_files.Count);
        foreach (var file in _files)
        {
            var path = strip is null ? file.Path : file.Path[strip.Length..];
            if (path == ReservedFolder || path.StartsWith(ReservedFolder + "/", StringComparison.Ordinal))
            {
                throw new SiteArchiveRefusedException("The archive holds a path under __orvano/, which is Orvano's own (the env script lives there).");
            }

            result.Add(file with { Path = path });
        }

        result.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        if (source is not null && !result.Any(f => f.Path == "package.json"))
        {
            throw new SiteArchiveRefusedException("A Next.js upload holds package.json at its root (after its single top folder, if any, is stripped).");
        }

        source?.LimitTo(limits.MaxSiteBytes, max => new SiteArchiveTooLargeException(
            $"The source is over {max / SiteUploadOptions.Mib} MiB as the tar its build reads, about 1 KiB for each entry included ({limits.SiteBytesSetting})."));

        return result;
    }

    private async Task ReadZipAsync(Stream body, CancellationToken cancellationToken)
    {
        var (path, copy) = files.CreateTemp("zip");
        await using (copy.ConfigureAwait(false))
        {
            try
            {
                await body.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
                copy.Position = 0;
                ZipArchive zip;
                IReadOnlyList<ZipDirectory.Header> headers;
                try
                {
                    zip = new ZipArchive(copy, ZipArchiveMode.Read, leaveOpen: true);
                    headers = ZipDirectory.Read(copy, limits.MaxFiles, TooManyEntries);
                }
                catch (InvalidDataException e)
                {
                    throw new SiteArchiveRefusedException(Sentence(e.Message.Length > 0 ? e.Message : ZipDirectory.NotAZip));
                }

                using (zip)
                {
                    if (headers.Count != zip.Entries.Count)
                    {
                        throw new SiteArchiveRefusedException("The zip's central directory does not match its entries.");
                    }

                    for (var i = 0; i < headers.Count; i++)
                    {
                        var entry = zip.Entries[i];
                        var header = headers[i];
                        CountEntry();
                        if (entry.IsEncrypted || header.Encrypted)
                        {
                            throw new SiteArchiveRefusedException("A zip entry is encrypted.");
                        }

                        if (header.Method is not (ZipDirectory.Stored or ZipDirectory.Deflate))
                        {
                            throw new SiteArchiveRefusedException("A zip entry uses a compression method other than stored or deflate.");
                        }

                        if ((((entry.ExternalAttributes >> 16) & 0xFFFF) & UnixTypeMask) == UnixLinkType)
                        {
                            throw new SiteArchiveRefusedException("A zip entry is a symbolic link; only files and folders are allowed.");
                        }

                        if (entry.FullName.EndsWith('/'))
                        {
                            if (entry.Length != 0)
                            {
                                throw new SiteArchiveRefusedException("A zip folder entry holds data.");
                            }

                            AddFolder(entry.FullName);
                            continue;
                        }

                        try
                        {
                            var data = entry.Open();
                            await using (data.ConfigureAwait(false))
                            {
                                var unixMode = (entry.ExternalAttributes >> 16) & 0x1FF;
                                var mode = unixMode == 0 ? ZipDefaultMode : (UnixFileMode)unixMode;
                                await AddFileAsync(entry.FullName, data, countInflated: true, mode, cancellationToken).ConfigureAwait(false);
                            }
                        }
                        catch (InvalidDataException)
                        {
                            throw new SiteArchiveRefusedException("A zip entry is damaged.");
                        }
                    }
                }
            }
            finally
            {
                SiteFiles.TryDelete(path);
            }
        }
    }

    private async Task ReadTarGzAsync(Stream body, CancellationToken cancellationToken)
    {
        var gzip = new GZipStream(body, CompressionMode.Decompress, leaveOpen: true);
        await using (gzip.ConfigureAwait(false))
        {
            // Every inflated byte counts, headers and long name records included.
            var inflated = new CappedReadStream(gzip, limits.MaxSiteBytes, SiteTooLarge);
            try
            {
                var reader = new SourceTarReader(inflated);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.GetNextEntryAsync(cancellationToken).ConfigureAwait(false) is { } entry)
                    {
                        switch (entry.EntryType)
                        {
                            case TarEntryType.GlobalExtendedAttributes:
                                // A pax global header (git archive writes one) describes no file.
                                break;
                            case TarEntryType.Directory:
                                CountEntry();
                                AddFolder(entry.Name);
                                break;
                            case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                                CountEntry();
                                await AddFileAsync(entry.Name, entry.DataStream ?? Stream.Null, countInflated: false, entry.Mode, cancellationToken).ConfigureAwait(false);
                                break;
                            case TarEntryType.SymbolicLink:
                                throw new SiteArchiveRefusedException("The archive holds a symbolic link; only files and folders are allowed.");
                            case TarEntryType.HardLink:
                                throw new SiteArchiveRefusedException("The archive holds a hard link; only files and folders are allowed.");
                            default:
                                throw new SiteArchiveRefusedException($"The archive holds a {entry.EntryType} entry; only files and folders are allowed.");
                        }
                    }
                }

                var rest = new byte[64 * 1024];
                int n;
                while ((n = await inflated.ReadAsync(rest, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (rest.AsSpan(0, n).ContainsAnyExcept((byte)0))
                    {
                        throw new SiteArchiveRefusedException("The archive holds data after the end of the tar.");
                    }
                }
            }
            catch (NotSupportedException)
            {
                throw new SiteArchiveRefusedException("The archive holds an entry type that is not allowed, such as a sparse file.");
            }
            catch (Exception e) when (e is InvalidDataException or FormatException or EndOfStreamException or ArgumentException)
            {
                throw new SiteArchiveRefusedException("The upload is not a readable gzipped tar.");
            }
        }
    }

    private void CountEntry()
    {
        if (++_entries > limits.MaxFiles)
        {
            throw TooManyEntries();
        }
    }

    private SiteArchiveTooLargeException TooManyEntries() => new($"The archive has more than {limits.MaxFiles} entries ({limits.FilesSetting}).");

    private void AddFolder(string name)
    {
        if (Clean(name) is not { } path)
        {
            return;
        }

        IReadOnlyList<string> parents;
        bool isNew;
        try
        {
            (parents, isNew) = _paths.AddFolder(path);
        }
        catch (SourcePathException e)
        {
            throw Refused(e.Message);
        }

        Track(path, folder: true);
        if (source is not null)
        {
            foreach (var parent in parents)
            {
                source.AddFolder(parent);
            }

            if (isNew)
            {
                source.AddFolder(path);
            }
        }
    }

    private async Task AddFileAsync(string name, Stream data, bool countInflated, UnixFileMode mode, CancellationToken cancellationToken)
    {
        if (Clean(name) is not { } path)
        {
            await Drain(data, countInflated, cancellationToken).ConfigureAwait(false);
            return;
        }

        IReadOnlyList<string> parents;
        try
        {
            parents = _paths.AddFile(path);
        }
        catch (SourcePathException e)
        {
            throw Refused(e.Message);
        }

        Track(path, folder: false);
        if (source is not null)
        {
            foreach (var parent in parents)
            {
                source.AddFolder(parent);
            }

            await AddSourceFileAsync(source, path, mode, data, countInflated, cancellationToken).ConfigureAwait(false);
            return;
        }

        string? tempPath = null;
        FileStream? temp = null;
        if (!dryRun)
        {
            (tempPath, temp) = files.CreateTemp("blob");
        }

        var placed = false;
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;
            var buffer = new byte[81920];
            int n;
            while ((n = await data.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                size += n;
                if (countInflated)
                {
                    TakeInflated(n);
                }

                hash.AppendData(buffer, 0, n);
                if (temp is not null)
                {
                    await temp.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                }
            }

            if (temp is not null)
            {
                await temp.DisposeAsync().ConfigureAwait(false);
            }

            var sha = hash.GetHashAndReset();
            var hex = Convert.ToHexStringLower(sha);
            _files.Add(new ArchiveFile(path, sha, size));
            if (knownBlobs.Contains(hex) || !_stored.Add(hex))
            {
                return;
            }

            if (storedBefore + NewBytes + size > limits.MaxStoredBytesPerProject)
            {
                throw new SiteStorageFullException(
                    $"The project's sites would hold more than {limits.MaxStoredBytesPerProject / SiteUploadOptions.Mib} MiB (Sites:Uploads:MaxStoredMbPerProject).");
            }

            NewBytes += size;
            _newBlobs.Add((sha, size));
            if (tempPath is not null)
            {
                _fresh.Add(sha);
                files.Place(tempPath, projectId, siteId, sha);
                placed = true;
            }
        }
        finally
        {
            if (temp is not null)
            {
                await temp.DisposeAsync().ConfigureAwait(false);
            }

            if (tempPath is not null && !placed)
            {
                SiteFiles.TryDelete(tempPath);
            }
        }
    }

    /// <summary>Source mode: the file goes through a private buffer file (a tar entry needs its length first) into the tar.</summary>
    private async Task AddSourceFileAsync(SourceTar tar, string path, UnixFileMode mode, Stream data, bool countInflated, CancellationToken cancellationToken)
    {
        var (bufferPath, buffer) = files.CreateTemp("entry");
        try
        {
            await using (buffer.ConfigureAwait(false))
            {
                var chunk = new byte[81920];
                long size = 0;
                int n;
                while ((n = await data.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    size += n;
                    if (countInflated)
                    {
                        TakeInflated(n);
                    }

                    await buffer.WriteAsync(chunk.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                }

                buffer.Position = 0;
                await tar.AddFileAsync(path, mode, buffer, cancellationToken).ConfigureAwait(false);
                _files.Add(new ArchiveFile(path, [], size));
            }
        }
        finally
        {
            SiteFiles.TryDelete(bufferPath);
        }
    }

    private async Task Drain(Stream data, bool countInflated, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        int n;
        while ((n = await data.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (countInflated)
            {
                TakeInflated(n);
            }
        }
    }

    private void TakeInflated(int n)
    {
        _inflated += n;
        if (_inflated > limits.MaxSiteBytes)
        {
            throw SiteTooLarge();
        }
    }

    private SiteArchiveTooLargeException SiteTooLarge() =>
        new SiteArchiveTooLargeException($"The archive's files are over {limits.MaxSiteBytes / SiteUploadOptions.Mib} MiB unpacked ({limits.SiteBytesSetting}).");

    private void Track(string path, bool folder)
    {
        var slash = path.IndexOf('/', StringComparison.Ordinal);
        if (slash >= 0)
        {
            _topFolders.Add(path[..slash]);
        }
        else if (folder)
        {
            _topFolders.Add(path);
        }
        else
        {
            _rootHasFile = true;
        }
    }

    /// <summary>
    /// The clean path, or null for an entry that is dropped: <c>__MACOSX/</c>, <c>.DS_Store</c>, an AppleDouble <c>._*</c> entry
    /// (macOS <c>tar</c> writes one beside every file and folder, <c>._out</c> at the root included, which would otherwise
    /// block the top folder strip), and the root itself.
    /// </summary>
    private static string? Clean(string name)
    {
        var path = SourcePaths.Clean(name)
            ?? throw new SiteArchiveRefusedException(
                "An entry has an absolute path, a .. or . segment, an empty segment, a backslash or control character, or a path over 1024 bytes.");
        if (path.Length == 0 || path == "__MACOSX" || path.StartsWith("__MACOSX/", StringComparison.Ordinal)
            || path == ".DS_Store" || path.EndsWith("/.DS_Store", StringComparison.Ordinal)
            || path[(path.LastIndexOf('/') + 1)..].StartsWith("._", StringComparison.Ordinal))
        {
            return null;
        }

        return path;
    }

    private static SiteArchiveRefusedException Refused(string reason) => new(Sentence(reason));

    private static string Sentence(string reason) =>
        reason.Length == 0 ? reason : char.ToUpperInvariant(reason[0]) + reason[1..] + (reason.EndsWith('.') ? "" : ".");
}
