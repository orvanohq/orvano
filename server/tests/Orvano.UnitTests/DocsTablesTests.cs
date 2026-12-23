using System.Text.Json;
using System.Text.RegularExpressions;
using Orvano.Infrastructure.Events;

namespace Orvano.UnitTests;

/// <summary>
/// Spec 0099, AC-20 and AC-21: the lists the docs repeat from code. The MCP page's tool tables hold every tool with its
/// scope and its destructive mark, and the webhooks page's "Event types" table every type that may leave the server.
/// </summary>
public sealed partial class DocsTablesTests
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

    private static string Page(string id) =>
        File.ReadAllText(Path.Combine([Root, "website", "src", "content", "docs", "docs", .. id.Split('/')])).ReplaceLineEndings("\n");

    /// <summary>The text from a level two heading to the next one.</summary>
    private static string Section(string page, string heading)
    {
        var start = page.IndexOf("\n## " + heading + "\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"The page has no section '{heading}'.");
        var end = page.IndexOf("\n## ", start + 1, StringComparison.Ordinal);
        return end < 0 ? page[start..] : page[start..end];
    }

    [GeneratedRegex(@"^\| `(?<tool>[a-z_]+)`(?<destructive> \(destructive\))? +\| (?:`(?<scope>[a-z_.]+)`|(?<any>any)) +\|", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex ToolRow();

    [GeneratedRegex(@"^\| `(?<type>[a-z_.]+)` +\|", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex TypeRow();

    // covers: spec 0099, AC-20
    [Fact]
    public void The_mcp_page_lists_every_tool_with_its_scope_and_mark()
    {
        using var contract = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Root, "contract", "openapi.json")));
        var expected = new List<string>();
        foreach (var operation in contract.RootElement.GetProperty("paths").EnumerateObject().SelectMany(path => path.Value.EnumerateObject()))
        {
            if (operation.Value.ValueKind != JsonValueKind.Object || !operation.Value.TryGetProperty("x-mcp", out var tool))
            {
                continue;
            }

            var scope = operation.Value.TryGetProperty("x-orvano-agent-scope", out var agent) ? agent.GetString()
                : operation.Value.TryGetProperty("x-orvano-scope", out var plain) ? plain.GetString() : "none";
            expected.Add(Line(tool.GetProperty("tool").GetString()!, scope == "none" ? "any" : scope!, tool.GetProperty("destructive").GetBoolean()));
        }

        var shown = ToolRow().Matches(Section(Page("start/mcp.mdx"), "The tools"))
            .Select(m => Line(m.Groups["tool"].Value, m.Groups["any"].Success ? "any" : m.Groups["scope"].Value, m.Groups["destructive"].Success))
            .ToList();

        Assert.True(expected.Count > 50, $"Only {expected.Count} tools found in the contract.");
        Assert.Equal(expected.Order(StringComparer.Ordinal), shown.Order(StringComparer.Ordinal));

        static string Line(string tool, string scope, bool destructive) => $"{tool} {scope}{(destructive ? " destructive" : "")}";
    }

    // covers: spec 0099, AC-21
    [Fact]
    public void The_webhooks_page_lists_every_deliverable_event_type()
    {
        var shown = TypeRow().Matches(Section(Page("webhooks/index.mdx"), "Event types")).Select(m => m.Groups["type"].Value);

        Assert.Equal(DeliverableEvents.All.Select(d => d.Type).Order(StringComparer.Ordinal), shown.Order(StringComparer.Ordinal));
    }
}
