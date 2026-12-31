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

    /// <summary><c>${NAME:+value}</c>: the value, only when the variable is set (spec 0105).</summary>
    [GeneratedRegex(@"\$\{[A-Z][A-Z0-9_]*:\+(?<value>[^${}]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex WhenSet();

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
            value = WhenSet().Replace(Inner().Replace(value, "<${name}>"), "${value}");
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

    /// <summary>The indented block under <paramref name="key"/>, a top level or service key at <paramref name="indent"/> spaces.</summary>
    private static List<string> Block(IEnumerable<string> lines, string key, int indent) =>
        [.. lines.SkipWhile(l => l.TrimEnd() != $"{new string(' ', indent)}{key}:").Skip(1)
            .TakeWhile(l => l.Length == 0 || l.StartsWith(new string(' ', indent + 1), StringComparison.Ordinal)).Where(l => l.Length > 0 && !l.TrimStart().StartsWith('#'))];

    // Spec 0101: Compose cannot change a network that is in use, so an upgrade would fail on a server that has it.
    [Fact]
    public void A_network_a_release_shipped_keeps_its_settings()
    {
        var networks = string.Join('\n', Block(Read("deploy", "compose.yaml").Split('\n'), "networks", 0)) + "\n";
        foreach (var shipped in new[] { "  edge: {}\n", "  egress: {}\n", "  data:\n    internal: true\n", "  executor:\n    internal: true\n", "  docker:\n    internal: true\n" })
        {
            Assert.Contains(shipped, networks, StringComparison.Ordinal);
        }
    }

    // Spec 0101: the Coolify and Dokploy page tells the reader what to delete from compose.yaml; what is left must still be whole.
    [Fact]
    public void The_compose_file_is_whole_after_the_deletions_of_the_platform_page()
    {
        var step = Read("website", "src", "content", "docs", "docs", "start", "coolify-and-dokploy.mdx").Split('\n').Single(l => l.StartsWith("2. Delete ", StringComparison.Ordinal));
        var deleted = Name().Matches(step[..step.IndexOf("Change nothing else", StringComparison.Ordinal)]).Select(m => m.Groups["name"].Value).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("caddy", deleted);

        var lines = Read("deploy", "compose.yaml").Split('\n');
        var services = Block(lines, "services", 0);
        var volumes = Block(lines, "volumes", 0).Select(l => l.Trim().Split(':')[0]).Where(v => !deleted.Contains(v)).ToList();
        var names = services.Where(l => l.StartsWith("  ", StringComparison.Ordinal) && l[2] != ' ').Select(l => l.Trim().TrimEnd(':')).Where(n => !deleted.Contains(n)).ToList();
        Assert.Contains("orvano", names);
        foreach (var name in names)
        {
            var body = Block(services, name, 2);
            var mounted = Block(body, "volumes", 4).Select(l => l.Trim()[2..].Split(':')[0]).Where(v => char.IsAsciiLetterLower(v[0]));
            Assert.All(mounted, volume => Assert.Contains(volume, volumes));
            var needed = Block(body, "depends_on", 4).Where(l => l[6] != ' ').Select(l => l.Trim().TrimStart('-').Trim().TrimEnd(':'));
            Assert.All(needed, service => Assert.Contains(service, names));
        }
    }

    [GeneratedRegex("`(?<name>[a-z-]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex Name();
}
