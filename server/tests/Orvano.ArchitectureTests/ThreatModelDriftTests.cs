using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// The threat model (<c>docs/security/threat-model.md</c>, spec 0097, AC-3) names, for every threat, the test that proves its
/// control. This keeps those names honest: every <c>`…Tests`</c> it names is a test class under <c>server/tests</c> or in
/// the CLI's or the C# SDK's tests, every <c>`…​.sh`</c> script it names exists, and every finding spec 0097 marks <c>fixed</c> names a test method (or, for a fix outside the .NET code, a CI script or an SDK test with its title)
/// that exists. A
/// renamed or deleted test fails here instead of leaving the model pointing at nothing.
/// </summary>
public sealed partial class ThreatModelDriftTests
{
    private static readonly string[] SkippedFolders = ["bin", "obj", "node_modules"];

    private static readonly string[] TestFolders = ["server/tests", "cli/Orvano.Cli.Tests", "sdks/csharp/Orvano.Sdk.Tests"];

    private static readonly string[] SdkTestFolders = ["sdks/ts/orvano/test", "sdks/dart/orvano/test"];

    [Fact]
    public void Every_test_class_the_threat_model_names_exists()
    {
        var root = RepoProjects.FindRepoRoot();
        var model = File.ReadAllText(Path.Combine(root, "docs", "security", "threat-model.md"));
        var named = TestNames(model).ToList();
        Assert.NotEmpty(named);

        var classes = TestClasses(root);
        var missing = named.Where(name => !classes.ContainsKey(name)).Distinct(StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0,
            $"docs/security/threat-model.md names test classes that do not exist (spec 0097, AC-3):{Environment.NewLine}{string.Join(Environment.NewLine, missing)}");
    }

    [Fact]
    public void Every_script_the_threat_model_names_exists()
    {
        var root = RepoProjects.FindRepoRoot();
        var model = File.ReadAllText(Path.Combine(root, "docs", "security", "threat-model.md"));
        var scripts = ScriptNames(model).Distinct(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(scripts);

        var missing = scripts.Where(script => !File.Exists(Path.Combine(root, script))
            && !File.Exists(Path.Combine(root, ".github", "scripts", script))).ToList();
        Assert.True(missing.Count == 0,
            $"docs/security/threat-model.md names scripts that do not exist (spec 0097, AC-3):{Environment.NewLine}{string.Join(Environment.NewLine, missing)}");
    }

    [Fact]
    public void Every_fixed_finding_names_a_test_that_exists()
    {
        var root = RepoProjects.FindRepoRoot();
        var spec = File.ReadAllText(Path.Combine(root, "docs", "specs", "0097-security-review-threat-model", "index.md"));
        var classes = TestClasses(root);

        var problems = new List<string>();
        foreach (var (id, evidence) in FixedFindings(spec))
        {
            // A fix outside the .NET code (the Caddyfile) is proved by a step of a CI script instead, named by its path.
            var tests = TestMethods(evidence).ToList();
            var scripts = ScriptNames(evidence).ToList();
            var sdkTests = SdkTests(evidence).ToList();
            if (tests.Count == 0 && scripts.Count == 0 && sdkTests.Count == 0)
            {
                problems.Add($"{id}: names no `Class.Method` test, no `.sh` script and no SDK test with its title");
            }

            // The TypeScript and Dart SDKs: `session.test.ts` "the test's title".
            problems.AddRange(sdkTests.Where(t => !SdkTestHolds(root, t.File, t.Title)).Select(t => $"{id}: no {t.File} holds the test \"{t.Title}\""));

            problems.AddRange(scripts.Where(script => !File.Exists(Path.Combine(root, script))).Select(script => $"{id}: no script {script}"));

            foreach (var (type, method) in tests)
            {
                if (!classes.TryGetValue(type, out var source))
                {
                    problems.Add($"{id}: no test class {type}");
                }
                else if (!source.Contains(method, StringComparison.Ordinal))
                {
                    problems.Add($"{id}: {type} has no {method}");
                }
            }
        }

        Assert.True(problems.Count == 0,
            $"A fixed finding in spec 0097 must name its regression test (AC-5):{Environment.NewLine}{string.Join(Environment.NewLine, problems)}");
    }

    [Theory]
    [InlineData("| E | x | y | `RoleTests`, `HostOnlyCookieTests` |", "RoleTests,HostOnlyCookieTests")]
    [InlineData("| S | x | `ICredentialCheck` | `deploy/smoke-test.sh` |", "")]
    public void The_scan_finds_the_named_tests(string line, string expected) =>
        Assert.Equal(expected.Length == 0 ? [] : expected.Split(','), TestNames(line));

    [Fact]
    public void The_scan_reads_a_fixed_finding_row()
    {
        const string Spec = """
            | ID | Severity | Boundary | What is weak | Location | Status | Evidence |
            |---|---|---|---|---|---|---|
            | SR-01 | High | B4 | x | `a.cs` | fixed | `FooTests.Bar_is_refused`, red before fix |
            | SR-02 | Low | B1 | y | `b.cs` | follow up | the invariant |
            """;
        var rows = FixedFindings(Spec).ToList();
        Assert.Equal([("SR-01", "`FooTests.Bar_is_refused`, red before fix")], rows);
        Assert.Equal([("FooTests", "Bar_is_refused")], TestMethods(rows[0].Evidence));
        Assert.Equal([("session.test.ts", "a call stays"), ("session_test.dart", "signOut ends")],
            SdkTests("`session.test.ts` \"a call stays\", `session_test.dart` \"signOut ends\", `other.test.ts`, red before fix"));
    }

    private static IEnumerable<string> TestNames(string text) =>
        TestNamePattern().Matches(text).Select(m => m.Groups[1].Value);

    private static IEnumerable<string> ScriptNames(string text) =>
        ScriptPattern().Matches(text).Select(m => m.Groups[1].Value);

    private static IEnumerable<(string Id, string Evidence)> FixedFindings(string spec) =>
        spec.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("| SR-", StringComparison.Ordinal))
            .Select(line => line.Split('|', StringSplitOptions.TrimEntries))
            .Where(cells => cells.Length >= 9 && cells[6] == "fixed")
            .Select(cells => (cells[1], cells[7]));

    private static IEnumerable<(string Type, string Method)> TestMethods(string evidence) =>
        TestMethodPattern().Matches(evidence).Select(m => (m.Groups[1].Value, m.Groups[2].Value));

    private static IEnumerable<(string File, string Title)> SdkTests(string evidence) =>
        SdkTestPattern().Matches(evidence).Select(m => (m.Groups[1].Value, m.Groups[2].Value));

    private static bool SdkTestHolds(string root, string file, string title) =>
        SdkTestFolders.SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), file, SearchOption.AllDirectories))
            .Any(path => File.ReadAllText(path).Contains(title, StringComparison.Ordinal));

    private static Dictionary<string, string> TestClasses(string root)
    {
        var classes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in TestFolders.SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories)))
        {
            if (Path.GetRelativePath(root, path).Replace('\\', '/').Split('/').Any(SkippedFolders.Contains))
            {
                continue;
            }

            var source = File.ReadAllText(path);
            foreach (Match match in ClassPattern().Matches(source))
            {
                classes[match.Groups[1].Value] = classes.TryGetValue(match.Groups[1].Value, out var earlier) ? earlier + source : source;
            }
        }

        return classes;
    }

    [GeneratedRegex(@"`([A-Z][A-Za-z0-9]*Tests)`")]
    private static partial Regex TestNamePattern();

    [GeneratedRegex(@"`([A-Za-z0-9_./-]+\.sh)`")]
    private static partial Regex ScriptPattern();

    [GeneratedRegex(@"`([A-Z][A-Za-z0-9]*Tests)\.([A-Za-z0-9_]+)`")]
    private static partial Regex TestMethodPattern();

    [GeneratedRegex("`([a-z_-]+(?:\\.test\\.ts|_test\\.dart))` \"([^\"]+)\"")]
    private static partial Regex SdkTestPattern();

    [GeneratedRegex(@"\bclass\s+([A-Z][A-Za-z0-9]*Tests)\b")]
    private static partial Regex ClassPattern();
}
