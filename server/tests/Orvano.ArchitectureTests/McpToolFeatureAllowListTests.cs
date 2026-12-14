using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// Only the MCP tool runner and the resource reader may make an <c>McpToolCallFeature</c> (spec 0080, AC-2): the feature
/// becomes the <c>mcp_tool</c> of every audit row its request writes, the "via MCP" mark the console shows. A maker
/// anywhere else could tag a change as made through MCP when it was not.
/// </summary>
public sealed partial class McpToolFeatureAllowListTests
{
    private static readonly string[] AllowedFiles =
    [
        "server/src/Modules/Orvano.Modules.Ai/Mcp/McpToolRunner.cs",
        "server/src/Modules/Orvano.Modules.Ai/Mcp/McpResourceReader.cs",
    ];

    [Fact]
    public void Only_the_tool_runner_and_the_resource_reader_make_the_mcp_mark()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = Directory.EnumerateFiles(Path.Combine(root, "server", "src"), "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.Contains("/bin/", StringComparison.Ordinal) && !path.Contains("/obj/", StringComparison.Ordinal))
            .Where(path => !AllowedFiles.Contains(path, StringComparer.Ordinal))
            .Where(path => MakesTheFeature(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only McpToolRunner and McpResourceReader may make McpToolCallFeature (spec 0080). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("Features = new Dictionary<Type, object> { [typeof(McpToolCallFeature)] = new McpToolCallFeature(\"x\") },")]
    [InlineData("context.Features.Set(new Orvano.Infrastructure.Api.InProcess.McpToolCallFeature(name));")]
    [InlineData("McpToolCallFeature mark = new(\"x\");")]
    [InlineData("context.Features.Set<McpToolCallFeature>(made);")]
    public void The_scan_catches_a_planted_maker(string source) => Assert.True(MakesTheFeature(source));

    [Theory]
    [InlineData("if (context.Features.Get<InProcess.McpToolCallFeature>() is { } tool)")]
    [InlineData("public sealed record McpToolCallFeature(string Tool);")]
    [InlineData("request.Features.TryGetValue(typeof(McpToolCallFeature), out var tool) && tool is McpToolCallFeature mcp")]
    public void The_scan_leaves_readers_alone(string source) => Assert.False(MakesTheFeature(source));

    [Fact]
    public void The_allow_list_points_at_files_that_exist_and_make_it()
    {
        var root = RepoProjects.FindRepoRoot();
        Assert.All(AllowedFiles, file =>
        {
            var path = Path.Combine(root, file);
            Assert.True(File.Exists(path), $"{file} is on the allow list but does not exist.");
            Assert.True(MakesTheFeature(File.ReadAllText(path)), $"{file} is on the allow list but makes no McpToolCallFeature.");
        });
    }

    internal static bool MakesTheFeature(string source) => Maker().IsMatch(source);

    // A construction (new McpToolCallFeature(...) or a target typed new), or setting the feature directly.
    [GeneratedRegex(@"new\s+(?:[\w.]+\.)?McpToolCallFeature\s*\(|\bMcpToolCallFeature\s+\w+\s*=\s*new\s*\(|Features\.Set\s*<\s*(?:[\w.]+\.)?McpToolCallFeature\s*>", RegexOptions.CultureInvariant)]
    private static partial Regex Maker();
}
