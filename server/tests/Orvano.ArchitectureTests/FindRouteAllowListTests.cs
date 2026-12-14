using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// <c>sites.find_route(text, uuid)</c> is the one read of sites across projects (spec 0076, "Data model"): the host branch
/// learns a request's project from it. Only the Sites module's <c>Serving</c> folder may call it; the module's
/// <c>Persistence</c> folder declares it (the migration and the grant). Tests and docs are not scanned.
/// </summary>
public sealed partial class FindRouteAllowListTests
{
    private static readonly string[] Allowed =
    [
        "server/src/Modules/Orvano.Modules.Sites/Serving/",
        "server/src/Modules/Orvano.Modules.Sites/Persistence/",
    ];

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    [Fact]
    public void Only_the_serving_folder_names_the_route_lookup_function()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(Path.Combine(root, "server", "src"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !Allowed.Any(a => path.StartsWith(a, StringComparison.Ordinal)) && NamesFunction(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only the Sites module's Serving folder may name find_route (spec 0076). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    /// <summary>The custom domain definer functions (spec 0083) and the only files that may name each.</summary>
    public static TheoryData<string, string[]> DomainFunctions => new()
    {
        { "domain_routes", ["server/src/Modules/Orvano.Modules.Sites/Domains/DomainRoutes.cs"] },
        { "due_domains", ["server/src/Modules/Orvano.Modules.Sites/Domains/DomainJobs.cs"] },
        { "holder_of", ["server/src/Modules/Orvano.Modules.Sites/Domains/DomainChecks.cs"] },
        { "make_due", ["server/src/Modules/Orvano.Modules.Sites/Domains/DomainJobs.cs"] },
    };

    [Theory]
    [MemberData(nameof(DomainFunctions))]
    public void Each_cross_project_domain_function_is_named_only_where_it_is_used(string function, string[] allowed)
    {
        var root = RepoProjects.FindRepoRoot();
        var pattern = new Regex($@"\b{function}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var files = SourceFiles(Path.Combine(root, "server", "src")).Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).ToList();
        var offenders = files
            .Where(path => !allowed.Contains(path, StringComparer.Ordinal) && !path.StartsWith(Allowed[1], StringComparison.Ordinal))
            .Where(path => pattern.IsMatch(File.ReadAllText(Path.Combine(root, path))))
            .ToList();
        Assert.True(offenders.Count == 0, $"Only {string.Join(", ", allowed)} may name sites.{function} (spec 0083). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
        Assert.All(allowed, path => Assert.True(pattern.IsMatch(File.ReadAllText(Path.Combine(root, path))), $"{path} is on the list but does not name {function}."));
    }

    [Theory]
    [InlineData("const string Sql = \"SELECT * FROM sites.find_route($1, $2)\";")]
    [InlineData("var sql = \"select id from FIND_ROUTE(@name, null)\";")]
    public void The_scan_catches_a_planted_call(string source) => Assert.True(NamesFunction(source));

    [Theory]
    [InlineData("var route = await routes.FindAsync(label, ct);")]
    [InlineData("SELECT * FROM sites.find_routes_archive")]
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

    [GeneratedRegex(@"\bfind_route\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FunctionName();
}
