using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// The backup record (spec 0092, "Data model"): <c>backups.runs</c>, <c>backups.run_projects</c> and
/// <c>backups.restores</c> carry <c>project_id</c> but no project wall (instance runs belong to no project, and one run
/// lock orders backups and restores across projects), so only the Backups module's
/// <c>Persistence</c> folder (the stores, the context and the migration) may name them. Tests and docs are not scanned.
/// </summary>
public sealed class BackupTablesAllowListTests
{
    private static readonly string[] SkippedFolders = ["bin", "obj"];

    private static readonly string[] Allowed = ["server/src/Modules/Orvano.Modules.Backups/Persistence/"];

    public static TheoryData<string> Names => ["runs", "run_projects", "restores"];

    [Theory]
    [MemberData(nameof(Names))]
    public void Only_the_backups_persistence_folder_names_it(string name)
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(Path.Combine(root, "server", "src"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !Allowed.Any(a => path.StartsWith(a, StringComparison.Ordinal)) && Mentions(File.ReadAllText(Path.Combine(root, path)), name))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only {string.Join(" and ", Allowed)} may name backups.{name} (spec 0092). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("SELECT * FROM backups.runs WHERE id = $1", "runs")]
    [InlineData("insert into BACKUPS.RUN_PROJECTS (run_id) values (@id)", "run_projects")]
    public void The_scan_catches_a_planted_use(string source, string name) => Assert.True(Mentions(source, name));

    [Theory]
    [InlineData("var runs = await store.ListAsync(ct);", "runs")]
    [InlineData("SELECT * FROM backups.runs_archive", "runs")]
    public void The_scan_leaves_other_names_alone(string source, string name) => Assert.False(Mentions(source, name));

    [Fact]
    public void The_allow_list_points_at_paths_that_exist()
    {
        var root = RepoProjects.FindRepoRoot();
        Assert.All(Allowed, path => Assert.True(Directory.Exists(Path.Combine(root, path)), $"{path} is on the allow list but does not exist."));
    }

    internal static bool Mentions(string source, string name) =>
        Regex.IsMatch(source, $@"\bbackups\s*\.\s*{Regex.Escape(name)}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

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
