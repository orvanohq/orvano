using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// <c>projects.list_web_origins()</c> and <c>projects.list_app_schemes()</c> are the reads across projects (spec 0012,
/// "Security model"; spec 0025): small openings in the second wall, for CORS and redirect checks only. Only the Projects
/// module's <c>Cors</c> folder may call them; the module's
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
            $"Only the Projects module's Cors folder may name list_web_origins or list_app_schemes (specs 0012, 0025). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("const string Sql = \"SELECT * FROM projects.list_web_origins()\";")]
    [InlineData("var sql = \"select project_id from LIST_WEB_ORIGINS()\";")]
    [InlineData("const string Sql = \"SELECT * FROM projects.list_app_schemes()\";")]
    public void The_scan_catches_a_planted_call(string source) => Assert.True(NamesFunction(source));

    [Theory]
    [InlineData("var origins = snapshot.IsKnown(origin);")]
    [InlineData("SELECT * FROM projects.list_web_origins_archive")]
    [InlineData("SELECT * FROM projects.list_app_schemes_old")]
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

    [GeneratedRegex(@"\b(list_web_origins|list_app_schemes)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FunctionName();
}
