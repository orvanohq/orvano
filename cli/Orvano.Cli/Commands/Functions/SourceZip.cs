using System.IO.Compression;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Functions;

/// <summary>What <see cref="SourceZip.PackAsync"/> wrote: the zip on disk, the files in it and what it left out.</summary>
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

    public static async Task<PackedSource> PackAsync(string folder, string runtime, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(folder))
        {
            throw CliErrors.InputInvalid($"{folder} is not a folder.", "Pass the function's folder with --dir, or run orvano functions create first.");
        }

        var excluded = Excluded(runtime).ToHashSet(StringComparer.Ordinal);
        var files = new List<(string Relative, string Full)>();
        var skipped = new List<string>();
        Walk(folder, "", excluded, files, skipped);
        files.Sort((a, b) => string.CompareOrdinal(a.Relative, b.Relative));
        skipped.Sort(StringComparer.Ordinal);
        if (files.Count == 0)
        {
            throw CliErrors.InputInvalid($"{folder} has no files to build.", "Put the function's source in the folder, or run orvano functions create to write a starter.");
        }

        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"orvano-source-{Guid.NewGuid():N}.zip");
        try
        {
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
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

    private static void Walk(string folder, string prefix, HashSet<string> excluded, List<(string, string)> files, List<string> skipped)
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
                    Walk(entry.FullName, relative + "/", excluded, files, skipped);
                }

                continue;
            }

            if ((entry.Attributes & (FileAttributes.Device | FileAttributes.ReparsePoint)) == 0)
            {
                files.Add((relative, entry.FullName));
            }
            else
            {
                skipped.Add(relative);
            }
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
