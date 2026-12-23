using System.Text.Json;
using System.Text.RegularExpressions;
using Orvano.Cli.Core;

namespace Orvano.Cli.Tests;

/// <summary>
/// Spec 0102, AC-3: the table of <c>/docs/operate/compatibility/</c> lists exactly the packages a release publishes, each
/// with the oldest runtime its own manifest asks for.
/// </summary>
public sealed partial class DocsCompatibilityTests
{
    private const string Page = "website/src/content/docs/docs/operate/compatibility.mdx";

    private static readonly string Root = RepoRoot();

    private static string RepoRoot()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Orvano.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No repo root above the test folder.");
        }

        return root;
    }

    private static string Read(string path) => File.ReadAllText(Path.Combine(Root, path)).ReplaceLineEndings("\n");

    [GeneratedRegex(@"^\| `(?<package>[^`]+)` +\| (?<from>[^|]+?) +\| (?<version>[^|]+?) +\| (?<needs>[^|]+?) +\|$", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex Row();

    /// <summary>The list <c>release-images.sh list</c> prints.</summary>
    [GeneratedRegex(@"^all_images=\((?<images>[^)]+)\)$", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex Images();

    /// <summary>The lowest version of a range such as <c>&gt;=22</c> or <c>^3.8.0</c>.</summary>
    private static string Lowest(string range)
    {
        var match = Range().Match(range);
        Assert.True(match.Success, $"{range} is not a range this test knows.");
        return match.Groups["version"].Value;
    }

    [GeneratedRegex(@"^(?:>=|\^)(?<version>\d+(?:\.\d+)*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Range();

    private static string Json(string path, params string[] keys)
    {
        using var document = JsonDocument.Parse(Read(path));
        return keys.Aggregate(document.RootElement, (element, key) => element.GetProperty(key)).GetString()!;
    }

    private static string Pubspec(string path, string key) =>
        Regex.Match(Read(path), $"(?m)^  {key}: \"?(?<value>[^\"\\n]+?)\"?$", RegexOptions.CultureInvariant).Groups["value"].Value;

    [Fact]
    public void The_table_lists_what_a_release_publishes_with_its_own_minimums()
    {
        var expected = new Dictionary<(string Package, string From), string>();
        var images = Images().Match(Read(".github/scripts/release-images.sh")).Groups["images"].Value.Split(' ');
        Assert.Contains("orvano", images);
        foreach (var image in images)
        {
            expected[($"ghcr.io/orvanohq/{image}", "GHCR")] = image.StartsWith("orvano-runtime-", StringComparison.Ordinal)
                ? "nothing, the server pulls it"
                : $"Docker Engine {DockerChecks.MinimumEngine}, Compose {DockerChecks.MinimumCompose}";
        }

        expected[(Json("cli/npm/package.json", "name"), "npm")] = $"Node.js {Lowest(Json("cli/npm/package.json", "engines", "node"))}";
        expected[(Json("sdks/ts/orvano/package.json", "name"), "npm")] = $"Node.js {Lowest(Json("sdks/ts/orvano/package.json", "engines", "node"))}";
        expected[("orvano", "pub.dev")] = $"Dart {Lowest(Pubspec("sdks/dart/orvano/pubspec.yaml", "sdk"))}";
        expected[("orvano_flutter", "pub.dev")] =
            $"Flutter {Lowest(Pubspec("sdks/dart/orvano_flutter/pubspec.yaml", "flutter"))}, Dart {Lowest(Pubspec("sdks/dart/orvano_flutter/pubspec.yaml", "sdk"))}";
        expected[("Orvano.Sdk", "NuGet")] = $".NET {TargetFramework()}";

        var rows = Row().Matches(Read(Page)).ToDictionary(row => (row.Groups["package"].Value, row.Groups["from"].Value), row => row.Groups["needs"].Value);

        Assert.Equal(expected.OrderBy(pair => pair.Key.ToString(), StringComparer.Ordinal), rows.OrderBy(pair => pair.Key.ToString(), StringComparer.Ordinal));
        Assert.All(Row().Matches(Read(Page)), row => Assert.Equal("the server's", row.Groups["version"].Value));
    }

    [Fact]
    public void The_page_names_the_peers_of_the_nextjs_part()
    {
        var next = Lowest(Json("sdks/ts/orvano/package.json", "peerDependencies", "next"));
        var react = Lowest(Json("sdks/ts/orvano/package.json", "peerDependencies", "react"));

        Assert.Contains($"needs Next.js {next} and React {react}.", Read(Page), StringComparison.Ordinal);
    }

    /// <summary>The page says Linux, macOS and Windows on x64 and arm64: every one is built, and nothing else is.</summary>
    [Fact]
    public void The_cli_is_built_for_the_systems_the_page_names()
    {
        var rids = Regex.Match(Read(".github/scripts/release-cli-lib.sh"), @"CLI_RIDS=\((?<rids>[^)]+)\)", RegexOptions.CultureInvariant).Groups["rids"].Value.Split(' ');

        Assert.Equal(["linux-arm64", "linux-x64", "osx-arm64", "osx-x64", "win-arm64", "win-x64"], rids.Order(StringComparer.Ordinal));
        Assert.Contains("runs on Linux, macOS and Windows, on x64 and arm64.", Read(Page), StringComparison.Ordinal);
    }

    private static string TargetFramework()
    {
        var text = Read("sdks/csharp/Orvano.Sdk/Orvano.Sdk.csproj") + Read("Directory.Build.props");
        var match = Regex.Match(text, @"<TargetFrameworks?>net(?<version>\d+)\.0</TargetFrameworks?>", RegexOptions.CultureInvariant);
        Assert.True(match.Success, "No single target framework found.");
        return match.Groups["version"].Value;
    }
}
