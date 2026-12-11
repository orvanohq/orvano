using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// The Database module reaches files only through <c>Orvano.Contracts.IFileReferences</c> (spec 0051, AC-14): no file of
/// it names a <c>storage.</c> table or function, so a file column can never read Storage's rows past its rules.
/// </summary>
public sealed class DatabaseNamesNoStorageTableTests
{
    private const string Database = "server/src/Modules/Orvano.Modules.Database";

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    [Fact]
    public void No_database_module_file_names_a_storage_table()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(Path.Combine(root, Database))
            .Where(path => Mentions(File.ReadAllText(path)))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"The Database module asks Storage through IFileReferences and never names a storage table (spec 0051). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("SELECT id FROM storage.files WHERE id = $1")]
    [InlineData("join STORAGE.BUCKETS b on b.id = f.bucket_id")]
    public void The_scan_catches_a_planted_use(string source) => Assert.True(Mentions(source));

    [Theory]
    [InlineData("// Storage decides, through IFileReferences.")]
    [InlineData("var bucket = column.Bucket; // Storage:RowLinks:Lifetime")]
    [InlineData("using Microsoft.EntityFrameworkCore.Storage.ValueConversion;")]
    public void The_scan_leaves_other_text_alone(string source) => Assert.False(Mentions(source));

    internal static bool Mentions(string source) =>
        Regex.IsMatch(source, @"(?<![\w.])storage\.[a-z_]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static IEnumerable<string> SourceFiles(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs"))
        {
            yield return file;
        }

        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            if (!SkippedFolders.Contains(Path.GetFileName(child), StringComparer.Ordinal))
            {
                foreach (var file in SourceFiles(child))
                {
                    yield return file;
                }
            }
        }
    }
}
