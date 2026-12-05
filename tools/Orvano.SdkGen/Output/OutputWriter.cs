using System.Text;
using Orvano.SdkGen.Targets;

namespace Orvano.SdkGen.Output;

/// <summary>
/// Compares the file sets with their owned folders, then writes, removes or reports (spec 0015, "The command"). A
/// target owns its folder: a file there it did not write is removed, and a file there without the generated header
/// stops the run before anything changes (AC-16). Nothing outside the owned folders is touched.
/// </summary>
internal static class OutputWriter
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly byte[] HeaderBytes = Utf8.GetBytes(TemplateRenderer.Header + "\n");

    /// <summary>One file that differs from what the generator would write.</summary>
    public sealed record Drift(string Path, string Line);

    /// <summary>Finds every owned file that has no generated header. A non empty answer stops the run.</summary>
    public static IReadOnlyList<string> ForeignFiles(string root, IEnumerable<FileSet> sets)
    {
        var result = new List<string>();
        foreach (var set in sets)
        {
            foreach (var path in Existing(root, set.OwnedFolder))
            {
                if (!StartsWithHeader(File.ReadAllBytes(Full(root, path))))
                {
                    result.Add($"{path} is not a generated file. Move it out of {set.OwnedFolder}.");
                }
            }
        }

        return result;
    }

    /// <summary>Writes every file that differs or is missing and removes every file no longer produced.</summary>
    public static void Write(string root, IEnumerable<FileSet> sets, TextWriter stdout)
    {
        foreach (var set in sets)
        {
            var existing = Existing(root, set.OwnedFolder).ToHashSet(StringComparer.Ordinal);
            foreach (var (path, text) in set.Files)
            {
                var full = Full(root, path);
                var bytes = Utf8.GetBytes(text);
                if (existing.Contains(path) && File.ReadAllBytes(full).AsSpan().SequenceEqual(bytes))
                {
                    stdout.WriteLine($"unchanged {path}");
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, bytes);
                stdout.WriteLine($"wrote {path}");
            }

            foreach (var path in existing.Where(p => !set.Files.ContainsKey(p)).Order(StringComparer.Ordinal))
            {
                File.Delete(Full(root, path));
                stdout.WriteLine($"removed {path}");
            }

            RemoveEmptyFolders(Full(root, set.OwnedFolder), keep: true);
        }
    }

    /// <summary>Every difference between the file sets and the owned folders, in path order. Writes nothing.</summary>
    public static IReadOnlyList<string> Check(string root, IEnumerable<FileSet> sets)
    {
        var problems = new List<string>();
        foreach (var set in sets)
        {
            var existing = Existing(root, set.OwnedFolder).ToHashSet(StringComparer.Ordinal);
            var paths = set.Files.Keys.Concat(existing).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            foreach (var path in paths)
            {
                if (!set.Files.TryGetValue(path, out var text))
                {
                    problems.Add($"{path} is no longer generated.");
                }
                else if (!existing.Contains(path))
                {
                    problems.Add($"{path} is missing.");
                }
                else
                {
                    var actual = File.ReadAllBytes(Full(root, path));
                    var expected = Utf8.GetBytes(text);
                    if (!actual.AsSpan().SequenceEqual(expected))
                    {
                        problems.Add($"{path} is out of date (first difference at line {FirstDifferentLine(actual, expected)}).");
                    }
                }
            }
        }

        return problems;
    }

    /// <summary>The 1 based line of the first byte that differs.</summary>
    public static int FirstDifferentLine(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> expected)
    {
        var line = 1;
        var length = Math.Min(actual.Length, expected.Length);
        for (var i = 0; i < length; i++)
        {
            if (actual[i] != expected[i])
            {
                return line;
            }

            if (actual[i] == (byte)'\n')
            {
                line++;
            }
        }

        return line;
    }

    private static bool StartsWithHeader(ReadOnlySpan<byte> bytes) => bytes.StartsWith(HeaderBytes);

    /// <summary>The files under an owned folder, relative to the root with <c>/</c>.</summary>
    private static IEnumerable<string> Existing(string root, string folder)
    {
        var full = Full(root, folder);
        if (!Directory.Exists(full))
        {
            return [];
        }

        return Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);
    }

    private static string Full(string root, string relative) => Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static void RemoveEmptyFolders(string folder, bool keep)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var sub in Directory.EnumerateDirectories(folder))
        {
            RemoveEmptyFolders(sub, keep: false);
        }

        if (!keep && !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
        }
    }
}
