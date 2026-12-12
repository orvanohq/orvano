namespace Orvano.ArchitectureTests;

/// <summary>
/// The two reads of OAuth codes across projects (spec 0063, AC-21): <c>ai.find_oauth_code(bytea)</c> for the token
/// endpoint and <c>ai.find_issuer_codes(uuid)</c> for the ending job. Each may be named only in its own folder of the
/// Ai module and in the module's <c>Persistence</c> folder (the migration and the grant). Tests and docs are not scanned.
/// </summary>
public sealed class OAuthFunctionAllowListTests
{
    private const string Ai = "server/src/Modules/Orvano.Modules.Ai/";

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    public static TheoryData<string> Functions => ["find_oauth_code", "find_issuer_codes"];

    private static string[] Allowed(string function) => function == "find_oauth_code"
        ? [Ai + "OAuth/", Ai + "Persistence/"]
        : [Ai + "AgentTokens/Ending/", Ai + "Persistence/"];

    [Theory]
    [MemberData(nameof(Functions))]
    public void Only_its_own_folder_names_each_function(string function)
    {
        var root = RepoProjects.FindRepoRoot();
        var allowed = Allowed(function);
        var offenders = SourceFiles(Path.Combine(root, "server", "src"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !allowed.Any(a => path.StartsWith(a, StringComparison.Ordinal))
                && AgentTokenFunctionAllowListTests.Names(File.ReadAllText(Path.Combine(root, path)), function))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only {string.Join(" and ", allowed)} may name {function} (spec 0063). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("SELECT project_id FROM ai.find_oauth_code($1)", "find_oauth_code")]
    [InlineData("select * from AI.FIND_ISSUER_CODES(@account)", "find_issuer_codes")]
    public void The_scan_catches_a_planted_call(string source, string function) => Assert.True(AgentTokenFunctionAllowListTests.Names(source, function));

    [Theory]
    [InlineData("SELECT * FROM ai.find_oauth_codes_archive", "find_oauth_code")]
    [InlineData("SELECT * FROM ai.find_issuer_tokens($1)", "find_issuer_codes")]
    public void The_scan_leaves_other_names_alone(string source, string function) => Assert.False(AgentTokenFunctionAllowListTests.Names(source, function));

    [Theory]
    [MemberData(nameof(Functions))]
    public void The_allow_list_points_at_folders_that_exist(string function)
    {
        var root = RepoProjects.FindRepoRoot();
        Assert.All(Allowed(function), folder => Assert.True(Directory.Exists(Path.Combine(root, folder)), $"{folder} is on the allow list but does not exist."));
    }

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
