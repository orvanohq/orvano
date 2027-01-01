using System.Formats.Tar;
using System.IO.Compression;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Functions;

/// <summary>What <c>SourceZip.PackAsync</c> wrote: the zip on disk, the files in it and what it left out.</summary>
internal sealed record PackedSource(string Path, IReadOnlyList<string> Files, IReadOnlyList<string> Skipped, long Bytes) : IDisposable
{
    public void Dispose()
    {
        try
        {
            File.Delete(Path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>What <see cref="SourceZip.PackAsync(string, IReadOnlyList{string}, IReadOnlyList{string}, PackHints, CancellationToken, Func{string, bool})"/> says when a folder is missing or empty.</summary>
/// <param name="NotAFolder">The hint when the folder does not exist.</param>
/// <param name="Empty">The words after the folder when it has no files, such as <c>has no files to build</c>.</param>
/// <param name="EmptyHint">The hint when it has no files.</param>
internal sealed record PackHints(string NotAFolder, string Empty, string EmptyHint);

/// <summary>
/// Packs a function's folder into the zip <c>functions build</c> uploads (spec 0055, AC-15): every regular file, in
/// ordinal path order with a fixed time, so the same folder always gives the same bytes. It leaves out <c>.git</c>,
/// <c>.orvano</c> and the runtime's own outputs (a folder of that name at any depth) and skips symbolic links, which the
/// caller reports as warnings. The server checks everything again; this only keeps the upload small and honest.
/// </summary>
internal static class SourceZip
{
    private static readonly DateTimeOffset FixedTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The folder names left out for a runtime, besides <c>.git</c> and <c>.orvano</c>.</summary>
    public static IReadOnlyList<string> Excluded(string runtime) => runtime switch
    {
        "node22" => [".git", ".orvano", "node_modules"],
        "dart3" => [".git", ".orvano", ".dart_tool", "build"],
        "dotnet10" => [".git", ".orvano", "bin", "obj"],
        _ => [".git", ".orvano"],
    };

    public static Task<PackedSource> PackAsync(string folder, string runtime, CancellationToken cancellationToken) =>
        PackAsync(folder, Excluded(runtime), [], new PackHints(
            "Pass the function's folder with --dir, or run orvano functions create first.",
            "has no files to build",
            "Put the function's source in the folder, or run orvano functions create to write a starter."), cancellationToken);

    /// <summary>
    /// Packs every regular file of <paramref name="folder"/> but the folders named in <paramref name="excludedFolders"/>
    /// and the files named in <paramref name="excludedFiles"/> (at any depth), in ordinal path order with a fixed time.
    /// <c>orvano sites deploy</c> (spec 0076, AC-15) shares it with <c>functions build</c>.
    /// </summary>
    public static async Task<PackedSource> PackAsync(string folder, IReadOnlyList<string> excludedFolders, IReadOnlyList<string> excludedFiles, PackHints hints,
        CancellationToken cancellationToken, Func<string, bool>? skipFile = null)
    {
        if (!Directory.Exists(folder))
        {
            throw CliErrors.InputInvalid($"{folder} is not a folder.", hints.NotAFolder);
        }

        var excluded = excludedFolders.ToHashSet(StringComparer.Ordinal);
        var excludedNames = excludedFiles.ToHashSet(StringComparer.Ordinal);
        var files = new List<(string Relative, string Full)>();
        var skipped = new List<string>();
        Walk(folder, "", excluded, excludedNames, skipFile, files, skipped);
        files.Sort((a, b) => string.CompareOrdinal(a.Relative, b.Relative));
        skipped.Sort(StringComparer.Ordinal);
        if (files.Count == 0)
        {
            throw CliErrors.InputInvalid($"{folder} {hints.Empty}.", hints.EmptyHint);
        }

        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"orvano-source-{Guid.NewGuid():N}.zip");
        var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, BufferSize = 81920, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            // The temporary folder may be shared, and the source may hold files only its owner can read.
            create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            await using (var output = new FileStream(path, create))
            await using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: false))
            {
                foreach (var (relative, full) in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = zip.CreateEntry(relative, CompressionLevel.Optimal);
                    entry.LastWriteTime = FixedTime;
                    entry.ExternalAttributes = (int)ModeOf(full) << 16;
                    await using var target = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
                    await using var source = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
                }
            }

            return new PackedSource(path, [.. files.Select(f => f.Relative)], skipped, new FileInfo(path).Length);
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    private static void Walk(string folder, string prefix, HashSet<string> excluded, HashSet<string> excludedNames, Func<string, bool>? skipFile,
        List<(string, string)> files, List<string> skipped)
    {
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
        {
            var relative = prefix + entry.Name;
            if (entry.LinkTarget is not null)
            {
                skipped.Add(relative);
                continue;
            }

            if (entry is DirectoryInfo)
            {
                if (!excluded.Contains(entry.Name))
                {
                    Walk(entry.FullName, relative + "/", excluded, excludedNames, skipFile, files, skipped);
                }

                continue;
            }

            if (excludedNames.Contains(entry.Name) || skipFile?.Invoke(entry.Name) == true)
            {
                continue;
            }

            if ((entry.Attributes & (FileAttributes.Device | FileAttributes.ReparsePoint)) == 0 && IsRegular((FileInfo)entry))
            {
                files.Add((relative, entry.FullName));
            }
            else
            {
                skipped.Add(relative);
            }
        }
    }

    // .NET says a named pipe and a socket are normal files, and opening a pipe waits for a writer. Both are empty, and the
    // tar writer reads an entry's real type without opening it.
    private static bool IsRegular(FileInfo file)
    {
        if (OperatingSystem.IsWindows() || file.Length > 0)
        {
            return true;
        }

        try
        {
            using var header = new MemoryStream();
            using (var writer = new TarWriter(header, TarEntryFormat.Pax, leaveOpen: true))
            {
                writer.WriteEntry(file.FullName, "entry");
            }

            header.Position = 0;
            using var reader = new TarReader(header);
            return reader.GetNextEntry()?.EntryType is TarEntryType.RegularFile;
        }
        catch (UnauthorizedAccessException)
        {
            // An empty file the user may not read: packing it says so.
            return true;
        }
        catch (IOException)
        {
            // A socket has no place in a tar.
            return false;
        }
    }

    // Keeps the executable bit, so a script the build runs stays runnable; everything else is 644.
    private static UnixFileMode ModeOf(string path)
    {
        const UnixFileMode Regular = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        if (OperatingSystem.IsWindows())
        {
            return Regular | (UnixFileMode)0x8000;
        }

        var executable = (File.GetUnixFileMode(path) & UnixFileMode.UserExecute) != 0;
        return Regular | (executable ? UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute : 0) | (UnixFileMode)0x8000;
    }
}
