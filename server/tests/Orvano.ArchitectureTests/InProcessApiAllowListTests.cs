using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// Only the in process folder and the Ai module's MCP folder may run requests in process (spec 0035): <c>InProcessApi</c>
/// sends a request through the whole <c>/v1</c> pipeline as the agent the outer request proved, so any other caller would
/// be a way around the HTTP edge. The two files that register it and build its branch are named here one by one.
/// </summary>
public sealed partial class InProcessApiAllowListTests
{
    private static readonly string[] AllowedFolders =
    [
        "server/src/Orvano.Infrastructure/Api/InProcess/",
        "server/src/Modules/Orvano.Modules.Ai/Mcp/",
    ];

    private static readonly string[] AllowedFiles =
    [
        "server/src/Orvano.Infrastructure/Api/ApiApplicationBuilderExtensions.cs",
        "server/src/Orvano.Infrastructure/Api/ApiServiceCollectionExtensions.cs",
    ];

    [Fact]
    public void Only_the_mcp_folder_runs_requests_in_process()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = Directory.EnumerateFiles(Path.Combine(root, "server", "src"), "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.Contains("/bin/", StringComparison.Ordinal) && !path.Contains("/obj/", StringComparison.Ordinal))
            .Where(path => !AllowedFolders.Any(folder => path.StartsWith(folder, StringComparison.Ordinal)) && !AllowedFiles.Contains(path, StringComparer.Ordinal))
            .Where(path => NamesInProcessApi(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only Api/InProcess/ and the Ai module's Mcp/ may name InProcessApi (spec 0035). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("internal sealed class Sneaky(InProcessApi api)")]
    [InlineData("var api = services.GetRequiredService<Orvano.Infrastructure.Api.InProcess.InProcessApi>();")]
    public void The_scan_catches_a_planted_use(string source) => Assert.True(NamesInProcessApi(source));

    [Theory]
    [InlineData("var request = new InProcessRequest(op, \"GET\", path, query, null, headers, null);")]
    [InlineData("// runs in process")]
    public void The_scan_leaves_other_names_alone(string source) => Assert.False(NamesInProcessApi(source));

    [Fact]
    public void The_allow_list_points_at_places_that_exist()
    {
        var root = RepoProjects.FindRepoRoot();
        Assert.All(AllowedFolders, folder => Assert.True(Directory.Exists(Path.Combine(root, folder)), $"{folder} is on the allow list but does not exist."));
        Assert.All(AllowedFiles, file => Assert.True(File.Exists(Path.Combine(root, file)), $"{file} is on the allow list but does not exist."));
    }

    internal static bool NamesInProcessApi(string source) => Use().IsMatch(source);

    [GeneratedRegex(@"\bInProcessApi\b", RegexOptions.CultureInvariant)]
    private static partial Regex Use();
}
