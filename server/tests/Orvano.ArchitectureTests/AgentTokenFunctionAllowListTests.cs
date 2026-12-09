using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// The two reads of agent tokens across projects (spec 0033, AC-20): <c>ai.find_agent_token(bytea)</c> for the agent
/// stage and <c>ai.find_issuer_tokens(uuid)</c> for the ending job. Each may be named only in its own folder of the Ai
/// module and in the module's <c>Persistence</c> folder (the migration and the grant). Tests and docs are not scanned.
/// </summary>
public sealed class AgentTokenFunctionAllowListTests
{
    private const string Ai = "server/src/Modules/Orvano.Modules.Ai/";

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    public static TheoryData<string> Functions => ["find_agent_token", "find_issuer_tokens"];

    private static string[] Allowed(string function) => function == "find_agent_token"
        ? [Ai + "AgentTokens/Identify/", Ai + "Persistence/"]
        : [Ai + "AgentTokens/Ending/", Ai + "Persistence/"];

    [Theory]
    [MemberData(nameof(Functions))]
    public void Only_its_own_folder_names_each_function(string function)
    {
        var root = RepoProjects.FindRepoRoot();
        var allowed = Allowed(function);
        var offenders = SourceFiles(Path.Combine(root, "server", "src"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !allowed.Any(a => path.StartsWith(a, StringComparison.Ordinal)) && Names(File.ReadAllText(Path.Combine(root, path)), function))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only {string.Join(" and ", allowed)} may name {function} (spec 0033). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("const string Sql = \"SELECT * FROM ai.find_agent_token($1)\";", "find_agent_token")]
    [InlineData("select id from AI.FIND_ISSUER_TOKENS(@account)", "find_issuer_tokens")]
    public void The_scan_catches_a_planted_call(string source, string function) => Assert.True(Names(source, function));

    [Theory]
    [InlineData("var token = await lookup.FindAsync(hash, ct);", "find_agent_token")]
    [InlineData("SELECT * FROM ai.find_agent_tokens_archive", "find_agent_token")]
    [InlineData("SELECT * FROM ai.find_agent_token($1)", "find_issuer_tokens")]
    public void The_scan_leaves_other_names_alone(string source, string function) => Assert.False(Names(source, function));

    [Theory]
    [MemberData(nameof(Functions))]
    public void The_allow_list_points_at_folders_that_exist(string function)
    {
        var root = RepoProjects.FindRepoRoot();
        Assert.All(Allowed(function), folder => Assert.True(Directory.Exists(Path.Combine(root, folder)), $"{folder} is on the allow list but does not exist."));
    }

    internal static bool Names(string source, string function) =>
        Regex.IsMatch(source, $@"\b{Regex.Escape(function)}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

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
