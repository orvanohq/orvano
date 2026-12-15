using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// The startup checks' instance wide reads (spec 0047, "Data model"): <c>storage.recent_blobs(integer)</c>, the only
/// read of <c>storage.files</c> across projects outside a project's wall, and <c>storage.store_identity</c>, the table
/// with no wall. Only <c>Blobs/StoreCheck.cs</c>, <c>Backups/StorageBackups.cs</c> (the store ID a backup records, spec 0092) and the Storage module's <c>Persistence</c> folder (the context, the
/// migration and the grant) may name them. Tests and docs are not scanned.
/// </summary>
public sealed class RecentBlobsAllowListTests
{
    private const string Storage = "server/src/Modules/Orvano.Modules.Storage/";

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    private static readonly string[] Allowed = [Storage + "Blobs/StoreCheck.cs", Storage + "Backups/StorageBackups.cs", Storage + "Persistence/"];

    public static TheoryData<string> Names => ["recent_blobs", "store_identity"];

    [Theory]
    [MemberData(nameof(Names))]
    public void Only_the_store_check_and_persistence_name_it(string name)
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(Path.Combine(root, "server", "src"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !Allowed.Any(a => path.StartsWith(a, StringComparison.Ordinal)) && Mentions(File.ReadAllText(Path.Combine(root, path)), name))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only {string.Join(" and ", Allowed)} may name {name} (spec 0047). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("SELECT * FROM storage.recent_blobs($1)", "recent_blobs")]
    [InlineData("insert into STORAGE.STORE_IDENTITY (id) values (@id)", "store_identity")]
    public void The_scan_catches_a_planted_use(string source, string name) => Assert.True(Mentions(source, name));

    [Theory]
    [InlineData("var recent = await blobs.RecentAsync(ct);", "recent_blobs")]
    [InlineData("SELECT * FROM storage.store_identity_archive", "store_identity")]
    public void The_scan_leaves_other_names_alone(string source, string name) => Assert.False(Mentions(source, name));

    [Fact]
    public void The_allow_list_points_at_paths_that_exist()
    {
        var root = RepoProjects.FindRepoRoot();
        Assert.All(Allowed, path => Assert.True(Directory.Exists(Path.Combine(root, path)) || File.Exists(Path.Combine(root, path)), $"{path} is on the allow list but does not exist."));
    }

    internal static bool Mentions(string source, string name) =>
        Regex.IsMatch(source, $@"\b{Regex.Escape(name)}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static IEnumerable<string> SourceFiles(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs"))
        {
            yield return file;
        }

        foreach (var sub in Directory.EnumerateDirectories(directory).Where(d => !SkippedFolders.Contains(Path.GetFileName(d))))
        {
            foreach (var file in SourceFiles(sub))
            {
                yield return file;
            }
        }
    }
}
