using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// A pattern that must match a whole text ends in <c>\z</c>: in .NET <c>$</c> also matches before a last line feed, so a
/// name checked with it may carry one. A <c>[RegularExpression]</c> attribute already asks for the whole text and keeps
/// <c>$</c>, which the contract needs, and so does a constant that is exported: its check adds <c>\z</c> to the same
/// text. Tests and multiline patterns are not scanned.
/// </summary>
public sealed partial class WholeTextPatternTests
{
    private static readonly string[] Folders = ["server/src", "cli/Orvano.Cli", "sdks/csharp", "tools"];

    // Reads the docs' own pages, one line at a time.
    private static readonly string[] AllowedFiles = ["server/src/Modules/Orvano.Modules.Ai/Docs/MdxConverter.cs"];

    [Fact]
    public void A_whole_text_pattern_ends_at_the_very_end()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = Folders
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.Contains("/bin/", StringComparison.Ordinal) && !path.Contains("/obj/", StringComparison.Ordinal)
                && !path.Contains(".Tests/", StringComparison.Ordinal) && !AllowedFiles.Contains(path, StringComparer.Ordinal))
            .SelectMany(path => OpenEnded(File.ReadAllText(Path.Combine(root, path))).Select(pattern => $"{path}: {pattern}"))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"End a pattern for a whole text in \\z: $ also matches before a last line feed. Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("""[GeneratedRegex("^[a-z]+$", RegexOptions.CultureInvariant)]""")]
    [InlineData("""[GeneratedRegex(@"^\d+$")]""")]
    [InlineData("""[System.Text.RegularExpressions.GeneratedRegex("^(a|b)*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]""")]
    [InlineData("[GeneratedRegex(\n        \"^[a-z]+$\",\n        RegexOptions.CultureInvariant)]")]
    [InlineData("[GeneratedRegex(Pattern, RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]")]
    [InlineData("[GeneratedRegex(McpResources.SlugPattern)]")]
    [InlineData("""var rule = new Regex("^[a-z]+$", RegexOptions.CultureInvariant);""")]
    [InlineData("""if (Regex.IsMatch(name, "^[a-z]+$"))""")]
    public void The_scan_catches_a_planted_pattern(string source) => Assert.Single(OpenEnded(source));

    [Theory]
    [InlineData("""[GeneratedRegex("^[a-z]+\\z", RegexOptions.CultureInvariant)]""")]
    [InlineData("""[GeneratedRegex(Whole + "\\z", RegexOptions.CultureInvariant)]""")]
    [InlineData("""[GeneratedRegex("^a$", RegexOptions.CultureInvariant | RegexOptions.Multiline)]""")]
    [InlineData("""[GeneratedRegex(@"(?m)^a$", RegexOptions.CultureInvariant)]""")]
    [InlineData("""[GeneratedRegex(@"^\s*(?<name>[a-z]+)=", RegexOptions.CultureInvariant)]""")]
    [InlineData("""[RegularExpression("^[a-z]+$")] string? name""")]
    [InlineData("""public const string Pattern = "^[a-z]+$";""")]
    public void The_scan_leaves_other_patterns_alone(string source) => Assert.Empty(OpenEnded(source));

    [Fact]
    public void The_allow_list_points_at_files_that_exist_and_need_it()
    {
        var root = RepoProjects.FindRepoRoot();
        Assert.All(AllowedFiles, file => Assert.NotEmpty(OpenEnded(File.ReadAllText(Path.Combine(root, file)))));
    }

    internal static IReadOnlyList<string> OpenEnded(string source) =>
    [
        .. Uses().Matches(source)
            .Where(use => !use.Value.Contains("Multiline", StringComparison.Ordinal) && !use.Value.Contains("\"(?m)", StringComparison.Ordinal))
            .Select(use => use.Groups["pattern"].Value)
            .Where(pattern => pattern.EndsWith("$\"", StringComparison.Ordinal) || !pattern.Contains('"', StringComparison.Ordinal)),
    ];

    // A [GeneratedRegex] with its first argument (one or more literals and names joined by +), or a literal given to Regex.
    [GeneratedRegex("""
        \bGeneratedRegex\(\s*(?<pattern>(?:@?"(?:[^"\\]|\\.|"")*"|[\w.]+)(?:\s*\+\s*(?:@?"(?:[^"\\]|\\.|"")*"|[\w.]+))*)[^\]]*\]
        |\b(?:new\s+Regex|Regex\.\w+)\([^;"]*(?<pattern>"(?:[^"\\]|\\.|"")*")[^;]*
        """, RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Uses();
}
