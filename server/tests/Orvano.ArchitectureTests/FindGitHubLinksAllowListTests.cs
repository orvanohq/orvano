using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// <c>functions.find_github_links(bigint, text)</c> (spec 0066) and <c>sites.find_github_links(bigint, text, integer)</c>
/// (spec 0087) are the reads of GitHub links across projects: small openings in the wall, for a delivery only, which names
/// a repository and no <c>Orvano-Project</c>. Only each module's <c>GitHub</c> folder may call its own; its
/// <c>Persistence</c> folder declares it (the migration and the grant), and neither module names the other's. The same holds
/// for <c>sites.prunable_sites</c>, the prune's one read across projects. Tests and docs are not scanned.
/// </summary>
public sealed partial class FindGitHubLinksAllowListTests
{
    private static readonly string[] FunctionsFolders =
    [
        "server/src/Modules/Orvano.Modules.Functions/GitHub/",
        "server/src/Modules/Orvano.Modules.Functions/Persistence/",
    ];

    private static readonly string[] SitesFolders =
    [
        "server/src/Modules/Orvano.Modules.Sites/GitHub/",
        "server/src/Modules/Orvano.Modules.Sites/Persistence/",
    ];

    private static readonly string[] Allowed = [.. FunctionsFolders, .. SitesFolders];

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    [Fact]
    public void Only_the_github_folder_names_the_link_lookup_function()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(Path.Combine(root, "server", "src"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !Allowed.Any(a => path.StartsWith(a, StringComparison.Ordinal)) && NamesFunction(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only the Functions and Sites GitHub folders may name find_github_links (spec 0066, 0087). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Fact]
    public void Neither_module_names_the_other_ones_lookup()
    {
        var root = RepoProjects.FindRepoRoot();
        var crossing = SourceFiles(Path.Combine(root, "server", "src"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => (FunctionsFolders.Any(a => path.StartsWith(a, StringComparison.Ordinal)) && SitesFunction().IsMatch(File.ReadAllText(Path.Combine(root, path))))
                || (SitesFolders.Any(a => path.StartsWith(a, StringComparison.Ordinal)) && FunctionsFunction().IsMatch(File.ReadAllText(Path.Combine(root, path)))))
            .ToList();

        Assert.True(crossing.Count == 0, $"A module named the other one's find_github_links:{Environment.NewLine}{string.Join(Environment.NewLine, crossing)}");
    }

    [Fact]
    public void Only_the_sites_github_folder_names_the_prune_lookup()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(Path.Combine(root, "server", "src"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !SitesFolders.Any(a => path.StartsWith(a, StringComparison.Ordinal)) && PrunableSites().IsMatch(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        Assert.True(offenders.Count == 0, $"Only the Sites GitHub folder may name prunable_sites (spec 0087). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("const string Sql = \"SELECT * FROM functions.find_github_links($1, $2)\";")]
    [InlineData("var sql = \"select function_id from FIND_GITHUB_LINKS(@repo, @branch)\";")]
    public void The_scan_catches_a_planted_call(string source) => Assert.True(NamesFunction(source));

    [Theory]
    [InlineData("var links = await GitHubLinkStore.FindForPushAsync(connection, push, ct);")]
    [InlineData("SELECT * FROM functions.find_github_links_archive")]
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

    [GeneratedRegex(@"\bfind_github_links\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FunctionName();

    [GeneratedRegex(@"\bsites\.find_github_links\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SitesFunction();

    [GeneratedRegex(@"\bfunctions\.find_github_links\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FunctionsFunction();

    [GeneratedRegex(@"\bprunable_sites\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrunableSites();
}
