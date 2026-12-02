using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// <c>projects.list_web_origins()</c> is the one read across projects (spec 0012, "Security model"): a small opening in
/// the second wall, for CORS only. Only the Projects module's <c>Cors</c> folder may call it; the module's
/// <c>Persistence</c> folder declares it (the migration and the grant). Tests and docs are not scanned.
/// </summary>
public sealed partial class WebOriginsAllowListTests
{
    private static readonly string[] Allowed =
    [
        "server/src/Modules/Orvano.Modules.Projects/Cors/",
        "server/src/Modules/Orvano.Modules.Projects/Persistence/",
    ];

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    [Fact]
    public void Only_the_cors_folder_names_the_web_origins_function()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(Path.Combine(root, "server", "src"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !Allowed.Any(a => path.StartsWith(a, StringComparison.Ordinal)) && NamesFunction(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only the Projects module's Cors folder may name list_web_origins (spec 0012). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("const string Sql = \"SELECT * FROM projects.list_web_origins()\";")]
    [InlineData("var sql = \"select project_id from LIST_WEB_ORIGINS()\";")]
    public void The_scan_catches_a_planted_call(string source) => Assert.True(NamesFunction(source));

    [Theory]
    [InlineData("var origins = snapshot.IsKnown(origin);")]
    [InlineData("SELECT * FROM projects.list_web_origins_archive")]
    public void The_scan_leaves_other_names_alone(string source) => Assert.False(NamesFunction(source));

    [Fact]
    public void The_allow_list_points_at_folders_that_exist()
    {
        var root = RepoProjects.FindRepoRoot();
        Assert.All(Allowed, folder => Assert.True(Directory.Exists(Path.Combine(root, folder)), $"{folder} is on the allow list but does not exist."));
    }

    internal static bool NamesFunction(string source) => FunctionName().IsMatch(source);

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

    [GeneratedRegex(@"\blist_web_origins\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FunctionName();
}
