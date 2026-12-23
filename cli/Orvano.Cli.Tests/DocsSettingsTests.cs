using System.Text.RegularExpressions;

namespace Orvano.Cli.Tests;

/// <summary>
/// Spec 0099, AC-19: the settings page lists every variable <c>deploy/compose.yaml</c> and <c>deploy/.env.example</c> read,
/// and shows the default the Compose file gives it.
/// </summary>
public sealed partial class DocsSettingsTests
{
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

    private static string Read(params string[] path) => File.ReadAllText(Path.Combine([Root, .. path])).ReplaceLineEndings("\n");

    [GeneratedRegex(@"\$\{(?<name>[A-Z][A-Z0-9_]*)", RegexOptions.CultureInvariant)]
    private static partial Regex Variable();

    [GeneratedRegex(@"^#? ?(?<name>[A-Z][A-Z0-9_]*)=", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex ExampleLine();

    [GeneratedRegex(@"^\| `(?<name>[A-Z][A-Z0-9_]*)` +\| (?<default>[^|]+?) +\|", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex Row();

    [GeneratedRegex(@"\$\{(?<name>[A-Z][A-Z0-9_]*)(?::?-[^${}]*)?\}", RegexOptions.CultureInvariant)]
    private static partial Regex Inner();

    /// <summary>Every variable the Compose file reads, with what follows its name: <c>:-value</c>, <c>:?message</c> or nothing.</summary>
    private static Dictionary<string, string> ComposeVariables()
    {
        var text = string.Join('\n', Read("deploy", "compose.yaml").Split('\n').Where(line => !line.TrimStart().StartsWith('#')));
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in Variable().Matches(text))
        {
            var (depth, at) = (1, match.Index + match.Length);
            for (; depth > 0; at++)
            {
                depth += text[at] switch { '{' => 1, '}' => -1, _ => 0 };
            }

            found.TryAdd(match.Groups["name"].Value, text[(match.Index + match.Length)..(at - 1)]);
        }

        return found;
    }

    /// <summary>The Default cell of a variable: its value in backticks (another variable inside it as <c>&lt;NAME&gt;</c>), "required" or "empty".</summary>
    private static string Cell(string rest)
    {
        if (rest.StartsWith(":?", StringComparison.Ordinal))
        {
            return "required";
        }

        var value = rest.TrimStart(':').TrimStart('-');
        while (Inner().IsMatch(value))
        {
            value = Inner().Replace(value, "<${name}>");
        }

        return value.Length == 0 ? "empty" : $"`{value}`";
    }

    // covers: spec 0099, AC-19
    [Fact]
    public void The_settings_page_lists_every_variable_with_its_default()
    {
        var compose = ComposeVariables();
        var names = compose.Keys.Concat(ExampleLine().Matches(Read("deploy", ".env.example")).Select(m => m.Groups["name"].Value))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        Assert.True(names.Count > 50, $"Only {names.Count} variables found.");

        var rows = Row().Matches(Read("website", "src", "content", "docs", "docs", "operate", "settings.mdx"))
            .ToDictionary(m => m.Groups["name"].Value, m => m.Groups["default"].Value, StringComparer.Ordinal);
        Assert.Equal(names, rows.Keys.Order(StringComparer.Ordinal));

        foreach (var (name, rest) in compose)
        {
            var expected = name == "ORVANO_VERSION" ? "your release" : Cell(rest);
            Assert.True(rows[name] == expected, $"{name}: the page says {rows[name]}, compose.yaml means {expected}.");
        }
    }
}
