using System.Formats.Tar;
using Orvano.Contracts;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Backups.Restore;

/// <summary>
/// Puts a folder back from its archive (spec 0092, AC-15 step 6): empties the folder's contents except the first level
/// work folders it excludes (the mount point stays), then extracts every entry through the shared <see cref="SourcePaths"/>
/// rules: no absolute path, no <c>..</c>, no link, only regular files and folders, owned by the process, with every entry's
/// metadata bounded (<see cref="SourceTarReader"/>). Safe to run again.
/// </summary>
internal static class ArchiveRestore
{
    private const UnixFileMode FolderMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileBits = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Removes the folder's contents except its excluded first level folders; makes the folder when missing.</summary>
    public static void Empty(IBackedUpRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var folder = new DirectoryInfo(root.Path);
        if (!folder.Exists)
        {
            folder.Create();
            return;
        }

        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if (root.Excluded.Contains(entry.Name, StringComparer.Ordinal))
            {
                continue;
            }

            if (entry is DirectoryInfo directory && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                directory.Delete(recursive: true);
            }
            else
            {
                entry.Delete();
            }
        }
    }

    /// <summary>
    /// Reads <paramref name="archive"/> and writes nothing: throws for an entry <see cref="ExtractAsync"/> would refuse, so
    /// a restore finds out before it changes anything.
    /// </summary>
    public static async Task CheckAsync(IBackedUpRoot root, Stream archive, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        var reader = new SourceTarReader(archive);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.GetNextEntryAsync(cancellationToken).ConfigureAwait(false) is { } entry)
            {
                _ = PathOf(root, entry);
            }
        }
    }

    /// <summary>Extracts <paramref name="archive"/> into the folder, refusing any entry the rules refuse.</summary>
    public static async Task ExtractAsync(IBackedUpRoot root, Stream archive, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        var reader = new SourceTarReader(archive);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.GetNextEntryAsync(cancellationToken).ConfigureAwait(false) is { } entry)
            {
                if (PathOf(root, entry) is not { } path)
                {
                    continue;
                }

                if (entry.EntryType == TarEntryType.Directory)
                {
                    MakeFolder(path);
                }
                else
                {
                    MakeFolder(Path.GetDirectoryName(path)!);
                    await WriteFileAsync(entry, path, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    // Where an entry goes, or null for one in an excluded folder; throws for one the rules refuse.
    private static string? PathOf(IBackedUpRoot root, TarEntry entry)
    {
        var name = SourcePaths.Clean(entry.Name);
        if (string.IsNullOrEmpty(name))
        {
            throw new RestoreException(RestoreReasons.VerifyFailed, $"The {root.Role} archive holds an entry with a path Orvano refuses.");
        }

        if (root.Excluded.Contains(name.Split('/')[0], StringComparer.Ordinal))
        {
            return null;
        }

        // The setting may end in a slash.
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.Path));
        var path = Path.GetFullPath(Path.Combine(target, name));
        if (!path.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new RestoreException(RestoreReasons.VerifyFailed, $"The {root.Role} archive holds an entry outside its folder.");
        }

        return entry.EntryType is TarEntryType.Directory or TarEntryType.RegularFile or TarEntryType.V7RegularFile
            ? path
            : throw new RestoreException(RestoreReasons.VerifyFailed, $"The {root.Role} archive holds an entry that is not a file or a folder.");
    }

    private static void MakeFolder(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, FolderMode);
        }
    }

    private static async Task WriteFileAsync(TarEntry entry, string path, CancellationToken cancellationToken)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = FileBits;
        }

        var output = new FileStream(path, options);
        await using (output.ConfigureAwait(false))
        {
            if (entry.DataStream is { } data)
            {
                await data.CopyToAsync(output, 1024 * 1024, cancellationToken).ConfigureAwait(false);
            }
        }

        File.SetLastWriteTimeUtc(path, entry.ModificationTime.UtcDateTime);
    }
}
