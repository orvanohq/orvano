using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// <c>auth.find_user_session(bytea)</c> is the one read of user sessions across projects (spec 0016, AC-18): a small
/// opening in the wall, for refresh only. Only the Auth module's <c>UserSessions</c> folder may call it; the module's
/// <c>Persistence</c> folder declares it (the migration and the grant). Tests and docs are not scanned.
/// </summary>
public sealed partial class FindUserSessionAllowListTests
{
    private static readonly string[] Allowed =
    [
        "server/src/Modules/Orvano.Modules.Auth/UserSessions/",
        "server/src/Modules/Orvano.Modules.Auth/Persistence/",
    ];

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    [Fact]
    public void Only_the_user_sessions_folder_names_the_session_lookup_function()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(Path.Combine(root, "server", "src"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !Allowed.Any(a => path.StartsWith(a, StringComparison.Ordinal)) && NamesFunction(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only the Auth module's UserSessions folder may name find_user_session (spec 0016). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("const string Sql = \"SELECT * FROM auth.find_user_session($1)\";")]
    [InlineData("var sql = \"select id from FIND_USER_SESSION(@hash)\";")]
    public void The_scan_catches_a_planted_call(string source) => Assert.True(NamesFunction(source));

    [Theory]
    [InlineData("var session = await lookup.FindByRefreshHashAsync(hash, ct);")]
    [InlineData("SELECT * FROM auth.find_user_sessions_archive")]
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

    [GeneratedRegex(@"\bfind_user_session\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FunctionName();
}
