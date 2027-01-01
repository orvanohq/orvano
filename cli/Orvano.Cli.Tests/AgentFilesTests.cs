using System.Text;
using Orvano.Cli.Commands.Init;

namespace Orvano.Cli.Tests;

/// <summary>Every merge case of <c>orvano init --agent</c> (spec 0079, AC-15 to AC-17).</summary>
public sealed class AgentFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "orvano-agent-files", Guid.NewGuid().ToString("N"));
    private readonly List<string> _notices = [];

    public AgentFilesTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static AgentEditor Editor(string name) => AgentEditor.Find(name)!;

    private void Put(string path, string text)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text, new UTF8Encoding(false));
    }

    private static string Text(PlannedFile file) => Encoding.UTF8.GetString(file.Content!);

    private PlannedFile Json(string editor, bool force = false, string? remote = null) =>
        AgentFiles.PlanJson(_root, Editor(editor), Editor(editor).Entry(remote), force, _notices);

    [Fact]
    public void A_missing_settings_file_is_created_with_only_the_entry()
    {
        var file = Json("copilot");

        Assert.Equal(FileAction.Create, file.Action);
        Assert.Equal("{\n  \"servers\": {\n    \"orvano\": {\n      \"type\": \"stdio\",\n      \"command\": \"orvano\",\n      \"args\": [\n        \"mcp\"\n      ]\n    }\n  }\n}\n", Text(file));
    }

    [Fact]
    public void The_docs_sample_is_what_init_writes_for_claude_code()
    {
        var sample = Path.Combine(ConfigFileTests.RepoRoot(), "website", "samples", "cli", "init", "mcp.json");

        // Prettier lays the sample out its own way, so this compares the members and their order, not the spacing.
        static string Compact(string json) => System.Text.Json.Nodes.JsonNode.Parse(json)!.ToJsonString();
        Assert.Equal(Compact(File.ReadAllText(sample)), Compact(Text(Json("claude"))));
    }

    [Fact]
    public void Other_servers_are_kept_in_their_order()
    {
        Put(".cursor/mcp.json", "{\n  \"mcpServers\": {\n    \"github\": { \"command\": \"gh\" }\n  },\n  \"other\": 1\n}\n");

        var file = Json("cursor");

        Assert.Equal(FileAction.Update, file.Action);
        var text = Text(file);
        Assert.True(text.IndexOf("\"github\"", StringComparison.Ordinal) < text.IndexOf("\"orvano\"", StringComparison.Ordinal));
        Assert.Contains("\"other\": 1", text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_equal_entry_is_unchanged_and_a_different_one_needs_force()
    {
        Put(".mcp.json", "{\"mcpServers\":{\"orvano\":{\"command\":\"orvano\",\"args\":[\"mcp\"]}}}");
        Assert.Equal(FileAction.Unchanged, Json("claude").Action);

        Put(".mcp.json", "{\"mcpServers\":{\"orvano\":{\"command\":\"/opt/bin/orvano\",\"args\":[\"mcp\"]}}}");
        var skipped = Json("claude");
        Assert.Equal(FileAction.Skip, skipped.Action);
        Assert.Equal("exists", skipped.Reason);
        Assert.Contains("\"orvano\"", skipped.Manual, StringComparison.Ordinal);

        var replaced = Json("claude", force: true);
        Assert.Equal(FileAction.Replace, replaced.Action);
        Assert.DoesNotContain("/opt/bin", Text(replaced), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\n  // my servers\n  \"mcpServers\": {}\n}\n")]
    [InlineData("{\"mcpServers\": {},}")]
    [InlineData("{\"mcpServers\": {}, \"mcpServers\": {}}")]
    [InlineData("{\"mcpServers\": []}")]
    [InlineData("[1, 2]")]
    [InlineData("not json")]
    public void A_file_init_cannot_fully_read_is_never_rewritten_even_with_force(string text)
    {
        Put(".mcp.json", text);

        var file = Json("claude", force: true);

        Assert.Equal(FileAction.Skip, file.Action);
        Assert.Equal("not_plain_json", file.Reason);
        Assert.Null(file.Content);
        Assert.NotNull(file.Manual);
    }

    [Fact]
    public void The_file_keeps_its_indent_line_ends_and_byte_order_mark()
    {
        var full = Path.Combine(_root, ".vscode", "mcp.json");
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("{\r\n    \"servers\": {}\r\n}")]);

        var file = Json("copilot");

        Assert.Equal(FileAction.Update, file.Action);
        Assert.Equal([0xEF, 0xBB, 0xBF], file.Content![..3]);
        var text = Encoding.UTF8.GetString(file.Content[3..]);
        Assert.StartsWith("{\r\n    \"servers\": {\r\n        \"orvano\": {", text, StringComparison.Ordinal);
        Assert.EndsWith("}\r\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\r", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_tab_indented_file_stays_tab_indented()
    {
        Put(".mcp.json", "{\n\t\"mcpServers\": {}\n}\n");

        Assert.StartsWith("{\n\t\"mcpServers\": {\n\t\t\"orvano\"", Text(Json("claude")), StringComparison.Ordinal);
    }

    [Fact]
    public void A_settings_file_that_is_a_link_is_skipped()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var outside = Path.Combine(_root, "..", Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(outside, "{}");
        try
        {
            File.CreateSymbolicLink(Path.Combine(_root, ".mcp.json"), outside);

            var file = Json("claude", force: true);

            Assert.Equal(FileAction.Skip, file.Action);
            Assert.Equal("link", file.Reason);
            Assert.NotNull(file.Manual);
        }
        finally
        {
            File.Delete(outside);
        }
    }

    [Fact]
    public void Gemini_gets_the_context_file_names_when_it_has_none()
    {
        var created = Json("gemini");
        Assert.Contains("\"fileName\": [\n      \"AGENTS.md\",\n      \"GEMINI.md\"\n    ]", Text(created), StringComparison.Ordinal);

        Put(".gemini/settings.json", "{\"mcpServers\":{\"orvano\":{\"command\":\"orvano\",\"args\":[\"mcp\"]}},\"context\":{\"fileName\":\"GEMINI.md\"}}");
        Assert.Equal(FileAction.Unchanged, Json("gemini").Action);
        Assert.Contains(_notices, n => n.Contains("context.fileName", StringComparison.Ordinal));

        _notices.Clear();
        Put(".gemini/settings.json", "{\"context\":{\"fileName\":[\"AGENTS.md\"]}}");
        var updated = Json("gemini");
        Assert.Equal(FileAction.Update, updated.Action);
        Assert.Empty(_notices);
        Assert.Contains("[\n      \"AGENTS.md\"\n    ]", Text(updated), StringComparison.Ordinal);

        Put(".gemini/settings.json", "{\"mcpServers\":{\"orvano\":{\"command\":\"mine\"}}}");
        var kept = Json("gemini");
        Assert.Equal(FileAction.Update, kept.Action);
        Assert.Contains("\"mine\"", Text(kept), StringComparison.Ordinal);
        Assert.Contains("\"GEMINI.md\"", Text(kept), StringComparison.Ordinal);
        Assert.Contains(_notices, n => n.StartsWith("Kept your own orvano entry", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("claude", """{"type":"http","url":"https://o.example.com/mcp"}""")]
    [InlineData("cursor", """{"url":"https://o.example.com/mcp"}""")]
    [InlineData("copilot", """{"type":"http","url":"https://o.example.com/mcp"}""")]
    [InlineData("gemini", """{"httpUrl":"https://o.example.com/mcp"}""")]
    public void Remote_entries_match_the_spec(string editor, string entry) =>
        Assert.Equal(entry, Editor(editor).Entry("https://o.example.com/mcp").ToJsonString());

    private PlannedFile Toml(string? remote = null) => AgentFiles.PlanToml(_root, Editor("codex"), AgentEditor.CodexTable(remote));

    [Fact]
    public void Codex_settings_are_created_appended_or_left_alone()
    {
        Assert.Equal("[mcp_servers.orvano]\ncommand = \"orvano\"\nargs = [\"mcp\"]\n", Text(Toml()));

        Put(".codex/config.toml", "model = \"o4\"\r\n[mcp_servers.github]\r\ncommand = \"gh\"");
        var appended = Toml();
        Assert.Equal(FileAction.Update, appended.Action);
        Assert.Equal("model = \"o4\"\r\n[mcp_servers.github]\r\ncommand = \"gh\"\r\n\r\n[mcp_servers.orvano]\r\ncommand = \"orvano\"\r\nargs = [\"mcp\"]\r\n", Text(appended));

        Put(".codex/config.toml", "model = \"o4\"\r\n\r\n[mcp_servers.orvano]\r\ncommand = \"orvano\"\r\nargs = [\"mcp\"]\r\n");
        Assert.Equal(FileAction.Unchanged, Toml().Action);
    }

    [Theory]
    [InlineData("[mcp_servers.orvano]\ncommand = \"/opt/orvano\"\n", "exists")]
    [InlineData("[mcp_servers.\"orvano\"]\nurl = \"x\"\n", "exists")]
    [InlineData("[ mcp_servers.orvano ]\ncommand = \"x\"\n", "exists")]
    [InlineData("[\"mcp_servers\".orvano]\ncommand = \"x\"\n", "exists")]
    [InlineData("[mcp_servers . 'orvano'] # mine\ncommand = \"x\"\n", "exists")]
    [InlineData("[mcp_servers.orvano.env]\nA = \"x\"\n", "exists")]
    [InlineData("[ mcp_servers ]\norvano = { command = \"x\" }\n", "exists")]
    [InlineData("\"mcp_servers\" . orvano . command = \"x\"\n", "exists")]
    [InlineData("[\"mcp\\u005Fservers\".orvano]\ncommand = \"x\"\n", "not_plain_toml")]
    [InlineData("mcp_servers.orvano.command = \"x\"\n", "exists")]
    [InlineData("mcp_servers = { github = { command = \"gh\" } }\n", "exists")]
    [InlineData("[mcp_servers]\norvano = { command = \"x\" }\n", "exists")]
    [InlineData("prompt = \"\"\"\n[mcp_servers.x]\n\"\"\"\n", "not_plain_toml")]
    public void Codex_settings_init_cannot_reason_about_are_skipped(string text, string reason)
    {
        Put(".codex/config.toml", text);

        var file = Toml();

        Assert.Equal(FileAction.Skip, file.Action);
        Assert.Equal(reason, file.Reason);
        Assert.Equal(AgentEditor.CodexTable(null), file.Manual);
    }

    [Theory]
    [InlineData("# [mcp_servers.orvano]\n")]
    [InlineData("[mcp_servers.orvano-old]\ncommand = \"x\"\n")]
    [InlineData("[profiles.\"a.b\"] # [x]\nmodel = \"o4\"\n")]
    public void A_table_of_another_name_does_not_count(string text)
    {
        Put(".codex/config.toml", text);

        Assert.Equal(FileAction.Update, Toml().Action);
    }

    private const string Block = "## Orvano\n\nHello.\n";

    private PlannedFile AgentsMd(bool force = false) => AgentFiles.PlanAgentsMd(_root, Block, force);

    [Fact]
    public void Agents_md_is_created_appended_and_then_unchanged()
    {
        Assert.Equal("<!-- orvano:start -->\n## Orvano\n\nHello.\n<!-- orvano:end -->\n", Text(AgentsMd()));

        Put("AGENTS.md", "# My app\r\nRules.");
        var appended = AgentsMd();
        Assert.Equal(FileAction.Update, appended.Action);
        Assert.Equal("# My app\r\nRules.\r\n\r\n<!-- orvano:start -->\r\n## Orvano\r\n\r\nHello.\r\n<!-- orvano:end -->\r\n", Text(appended));

        Put("AGENTS.md", Text(appended));
        Assert.Equal(FileAction.Unchanged, AgentsMd().Action);
    }

    [Fact]
    public void An_edited_block_needs_force_and_only_the_block_is_replaced()
    {
        Put("AGENTS.md", "# Mine\n\n<!-- orvano:start -->\nmy edit\n<!-- orvano:end -->\n\nAfter.\n");

        var skipped = AgentsMd();
        Assert.Equal(FileAction.Skip, skipped.Action);
        Assert.Equal("edited", skipped.Reason);

        var replaced = AgentsMd(force: true);
        Assert.Equal(FileAction.Replace, replaced.Action);
        Assert.Equal("# Mine\n\n<!-- orvano:start -->\n## Orvano\n\nHello.\n<!-- orvano:end -->\n\nAfter.\n", Text(replaced));
    }

    [Theory]
    [InlineData("<!-- orvano:start -->\nx\n")]
    [InlineData("<!-- orvano:end -->\nx\n<!-- orvano:start -->\n")]
    [InlineData("<!-- orvano:start -->\n<!-- orvano:end -->\n<!-- orvano:start -->\n<!-- orvano:end -->\n")]
    public void Broken_markers_are_never_rewritten(string text)
    {
        Put("AGENTS.md", text);

        var file = AgentsMd(force: true);

        Assert.Equal(FileAction.Skip, file.Action);
        Assert.Equal("markers_broken", file.Reason);
    }

    [Fact]
    public void Markers_inside_a_code_fence_do_not_count()
    {
        Put("AGENTS.md", "# Docs\n\n```md\n<!-- orvano:start -->\n```\n");

        var file = AgentsMd();

        Assert.Equal(FileAction.Update, file.Action);
        Assert.EndsWith("```\n\n<!-- orvano:start -->\n## Orvano\n\nHello.\n<!-- orvano:end -->\n", Text(file), StringComparison.Ordinal);
    }

    [Fact]
    public void Claude_md_is_created_kept_or_given_the_import_with_force()
    {
        Assert.Equal(AgentFiles.ClaudeFile, Text(AgentFiles.PlanClaudeMd(_root, false, _notices)));

        Put("CLAUDE.md", "# Notes\n  @AGENTS.md  \n");
        Assert.Equal(FileAction.Unchanged, AgentFiles.PlanClaudeMd(_root, false, _notices).Action);

        Put("CLAUDE.md", "# Notes");
        var skipped = AgentFiles.PlanClaudeMd(_root, false, _notices);
        Assert.Equal(FileAction.Skip, skipped.Action);
        Assert.Equal("no_import", skipped.Reason);
        Assert.Contains(_notices, n => n.Contains("@AGENTS.md", StringComparison.Ordinal));

        var updated = AgentFiles.PlanClaudeMd(_root, true, _notices);
        Assert.Equal(FileAction.Update, updated.Action);
        Assert.Equal("# Notes\n\n@AGENTS.md\n", Text(updated));
    }

    [Fact]
    public void Written_files_hold_no_token_or_project()
    {
        foreach (var editor in AgentEditor.All)
        {
            var text = editor.JsonKey is null ? AgentEditor.CodexTable(null) : editor.Entry(null).ToJsonString();
            Assert.DoesNotContain("prj_", text, StringComparison.Ordinal);
            Assert.DoesNotContain("orl_", text, StringComparison.Ordinal);
            Assert.DoesNotContain("ora_", text, StringComparison.Ordinal);
            Assert.DoesNotContain("header", text, StringComparison.OrdinalIgnoreCase);
        }
    }
}
