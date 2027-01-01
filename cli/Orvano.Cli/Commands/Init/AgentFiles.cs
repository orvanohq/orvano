using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Orvano.Cli.Commands.Init;

/// <summary>An editor <c>init --agent</c> writes MCP settings for (spec 0079, *Editors*).</summary>
internal sealed record AgentEditor(string Name, string SettingsPath, string? JsonKey)
{
    /// <summary>The editors, by their <c>--editor</c> name.</summary>
    public static IReadOnlyList<AgentEditor> All { get; } =
    [
        new("claude", ".mcp.json", "mcpServers"),
        new("codex", ".codex/config.toml", null),
        new("cursor", ".cursor/mcp.json", "mcpServers"),
        new("copilot", ".vscode/mcp.json", "servers"),
        new("gemini", ".gemini/settings.json", "mcpServers"),
    ];

    public static AgentEditor? Find(string name) => All.FirstOrDefault(e => e.Name == name);

    /// <summary>The <c>orvano</c> entry: the stdio <c>orvano mcp</c>, or the remote <c>/mcp</c> when <paramref name="remoteUrl"/> is set.</summary>
    public JsonObject Entry(string? remoteUrl) => (Name, remoteUrl) switch
    {
        ("copilot", null) => new JsonObject { ["type"] = "stdio", ["command"] = "orvano", ["args"] = new JsonArray("mcp") },
        (_, null) => new JsonObject { ["command"] = "orvano", ["args"] = new JsonArray("mcp") },
        ("claude" or "copilot", _) => new JsonObject { ["type"] = "http", ["url"] = remoteUrl },
        ("gemini", _) => new JsonObject { ["httpUrl"] = remoteUrl },
        _ => new JsonObject { ["url"] = remoteUrl },
    };

    /// <summary>Codex's table, exactly as <c>init</c> writes it (spec 0079, *Editors*), with <c>\n</c> line ends.</summary>
    public static string CodexTable(string? remoteUrl) => remoteUrl is null
        ? "[mcp_servers.orvano]\ncommand = \"orvano\"\nargs = [\"mcp\"]\n"
        : $"[mcp_servers.orvano]\nurl = \"{remoteUrl}\"\n";
}

/// <summary>
/// The agent files <c>init --agent</c> merges into (spec 0079, AC-15 to AC-17): the editors' MCP settings in JSON and TOML,
/// the <c>AGENTS.md</c> block, <c>CLAUDE.md</c> and Gemini CLI's context file names. Each planner only reads; it answers the
/// <see cref="PlannedFile"/> and never rewrites a file it cannot fully understand.
/// </summary>
internal static partial class AgentFiles
{
    public const string StartMarker = "<!-- orvano:start -->";
    public const string EndMarker = "<!-- orvano:end -->";
    public const string ClaudeImport = "@AGENTS.md";
    public const string ClaudeFile = "This project's context for AI tools lives in AGENTS.md.\n\n@AGENTS.md\n";

    private static readonly JsonDocumentOptions Strict = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        AllowDuplicateProperties = false,
    };

    /// <summary>The MCP settings of one JSON editor; for Gemini CLI also <c>context.fileName</c> (AC-17).</summary>
    public static PlannedFile PlanJson(string root, AgentEditor editor, JsonObject entry, bool force, List<string> notices)
    {
        var path = editor.SettingsPath;
        var full = FilePlan.FullPath(root, path);
        FilePlan.CheckFolders(root, path);
        var manual = ManualJson(editor.JsonKey!, entry);
        var gemini = editor.Name == "gemini";
        var look = FilePlan.Look(full);
        if (look.Link)
        {
            return Skipped(path, "link", manual);
        }

        if (!look.Exists)
        {
            var created = new JsonObject { [editor.JsonKey!] = new JsonObject { ["orvano"] = entry.DeepClone() } };
            if (gemini)
            {
                created["context"] = new JsonObject { ["fileName"] = new JsonArray("AGENTS.md", "GEMINI.md") };
            }

            return new PlannedFile(path, FileAction.Create, FilePlan.Utf8(Serialize(created, new JsonStyle("  ", "\n", false))));
        }

        if (!look.IsFile)
        {
            return Skipped(path, "not_plain_json", manual);
        }

        var bytes = look.Bytes!;
        var style = JsonStyle.Of(bytes);
        JsonObject document;
        try
        {
            document = JsonNode.Parse(style.Text(bytes), null, Strict) as JsonObject ?? throw new JsonException();
        }
        catch (JsonException)
        {
            return Skipped(path, "not_plain_json", manual, bytes);
        }

        var servers = document[editor.JsonKey!];
        if (servers is not null && servers is not JsonObject)
        {
            return Skipped(path, "not_plain_json", manual, bytes);
        }

        var current = (servers as JsonObject)?["orvano"];
        var action = FileAction.Unchanged;
        string? reason = null;
        if (servers is null)
        {
            document[editor.JsonKey!] = new JsonObject { ["orvano"] = entry.DeepClone() };
            action = FileAction.Update;
        }
        else if (current is null)
        {
            servers.AsObject()["orvano"] = entry.DeepClone();
            action = FileAction.Update;
        }
        else if (!JsonNode.DeepEquals(current, entry))
        {
            if (force)
            {
                servers.AsObject()["orvano"] = entry.DeepClone();
                action = FileAction.Replace;
            }
            else
            {
                action = FileAction.Skip;
                reason = "exists";
            }
        }

        if (gemini)
        {
            const string AgentsNotice = "Add AGENTS.md to context.fileName in .gemini/settings.json so Gemini CLI reads it.";
            var addContext = false;
            switch (document["context"])
            {
                case null:
                    document["context"] = new JsonObject { ["fileName"] = new JsonArray("AGENTS.md", "GEMINI.md") };
                    addContext = true;
                    break;
                case JsonObject context when context["fileName"] is null:
                    context["fileName"] = new JsonArray("AGENTS.md", "GEMINI.md");
                    addContext = true;
                    break;
                case JsonObject context when NamesAgents(context["fileName"]):
                    break;
                default:
                    notices.Add(AgentsNotice);
                    break;
            }

            // The context is added even when the person's own orvano entry stays as it is.
            if (addContext && action is FileAction.Unchanged or FileAction.Skip)
            {
                if (action == FileAction.Skip)
                {
                    notices.Add($"Kept your own orvano entry in {path}. Pass --force to replace it.");
                }

                action = FileAction.Update;
                reason = null;
            }
        }

        return action switch
        {
            FileAction.Unchanged => new PlannedFile(path, FileAction.Unchanged, null) { Before = bytes },
            FileAction.Skip => Skipped(path, reason!, manual, bytes),
            _ => new PlannedFile(path, action, style.Bytes(Serialize(document, style))) { Before = bytes },
        };
    }

    /// <summary>Codex's <c>.codex/config.toml</c>, never parsed: only the conservative line rules of AC-15.</summary>
    public static PlannedFile PlanToml(string root, AgentEditor editor, string table)
    {
        var path = editor.SettingsPath;
        var full = FilePlan.FullPath(root, path);
        FilePlan.CheckFolders(root, path);
        var look = FilePlan.Look(full);
        if (look.Link)
        {
            return Skipped(path, "link", table);
        }

        if (!look.Exists)
        {
            return new PlannedFile(path, FileAction.Create, FilePlan.Utf8(table));
        }

        if (!look.IsFile)
        {
            return Skipped(path, "not_plain_toml", table);
        }

        var bytes = look.Bytes!;
        var text = Encoding.UTF8.GetString(bytes);
        var lf = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (lf.Contains(table, StringComparison.Ordinal) && (lf.StartsWith(table, StringComparison.Ordinal) || lf.Contains("\n" + table, StringComparison.Ordinal)))
        {
            return new PlannedFile(path, FileAction.Unchanged, null) { Before = bytes };
        }

        if (lf.Contains("\"\"\"", StringComparison.Ordinal) || lf.Contains("'''", StringComparison.Ordinal))
        {
            return Skipped(path, "not_plain_toml", table, bytes);
        }

        var inServers = false;
        foreach (var raw in lf.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith('['))
            {
                if (TomlHeader(line) is not { } names)
                {
                    return Skipped(path, "not_plain_toml", table, bytes);
                }

                inServers = names is ["mcp_servers"];
                if (names is ["mcp_servers", "orvano", ..])
                {
                    return Skipped(path, "exists", table, bytes);
                }

                continue;
            }

            if (TomlKey(line, '=') is ["mcp_servers", "orvano", ..] || line.Contains("mcp_servers.orvano", StringComparison.Ordinal) || line.StartsWith("mcp_servers", StringComparison.Ordinal) && line.Contains('=', StringComparison.Ordinal)
                && line[..line.IndexOf('=', StringComparison.Ordinal)].Trim() == "mcp_servers"
                || inServers && (TomlKey(line, '=') is ["orvano", ..] || line.StartsWith("orvano", StringComparison.Ordinal) || line.StartsWith("\"orvano\"", StringComparison.Ordinal)))
            {
                return Skipped(path, "exists", table, bytes);
            }
        }

        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var builder = new StringBuilder(text);
        if (text.Length > 0 && !text.EndsWith('\n'))
        {
            builder.Append(newline);
        }

        if (text.Length > 0)
        {
            builder.Append(newline);
        }

        builder.Append(table.Replace("\n", newline, StringComparison.Ordinal));
        return new PlannedFile(path, FileAction.Update, FilePlan.Utf8(builder.ToString())) { Before = bytes };
    }

    /// <summary>The names in a table header such as <c>[ a . "b" ]</c> or <c>[[a]]</c>; <see langword="null"/> when it cannot be read.</summary>
    private static List<string>? TomlHeader(string line)
    {
        var brackets = line.StartsWith("[[", StringComparison.Ordinal) ? 2 : 1;
        return TomlKey(line[brackets..], ']');
    }

    /// <summary>The names of a dotted key up to <paramref name="end"/>, spaces and quotes taken off; <see langword="null"/> when it is no plain key.</summary>
    private static List<string>? TomlKey(string text, char end)
    {
        var names = new List<string>();
        while (TomlName().Match(text) is { Success: true } name)
        {
            names.Add(name.Groups[1].Success ? name.Groups[1].Value : name.Groups[2].Success ? name.Groups[2].Value : name.Groups[3].Value);
            text = text[name.Length..];
            if (text.StartsWith(end))
            {
                return names;
            }

            if (!text.StartsWith('.'))
            {
                return null;
            }

            text = text[1..];
        }

        return null;
    }

    // A bare, a literal or a basic name; one with an escape is not read.
    [GeneratedRegex("""^[ \t]*(?:([A-Za-z0-9_-]+)|'([^']*)'|"([^"\\]*)")[ \t]*""", RegexOptions.CultureInvariant)]
    private static partial Regex TomlName();

    /// <summary>The <c>AGENTS.md</c> block between the markers (AC-16).</summary>
    public static PlannedFile PlanAgentsMd(string root, string block, bool force)
    {
        var path = "AGENTS.md";
        var full = FilePlan.FullPath(root, path);
        var marked = $"{StartMarker}\n{block.TrimEnd('\n')}\n{EndMarker}\n";
        var look = FilePlan.Look(full);
        if (look.Link)
        {
            return Skipped(path, "link", null);
        }

        if (!look.Exists)
        {
            return new PlannedFile(path, FileAction.Create, FilePlan.Utf8(marked));
        }

        if (!look.IsFile)
        {
            return Skipped(path, "markers_broken", null);
        }

        var bytes = look.Bytes!;
        var text = Encoding.UTF8.GetString(bytes);
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var starts = new List<int>();
        var ends = new List<int>();
        string? fence = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (fence is null && (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal)))
            {
                fence = trimmed[..3];
                continue;
            }

            if (fence is not null)
            {
                if (trimmed.StartsWith(fence, StringComparison.Ordinal))
                {
                    fence = null;
                }

                continue;
            }

            if (trimmed == StartMarker)
            {
                starts.Add(i);
            }
            else if (trimmed == EndMarker)
            {
                ends.Add(i);
            }
        }

        if (starts.Count == 0 && ends.Count == 0)
        {
            var appended = new StringBuilder(text);
            if (text.Length > 0 && !text.EndsWith('\n'))
            {
                appended.Append(newline);
            }

            if (text.Length > 0)
            {
                appended.Append(newline);
            }

            appended.Append(marked.Replace("\n", newline, StringComparison.Ordinal));
            return new PlannedFile(path, FileAction.Update, FilePlan.Utf8(appended.ToString())) { Before = bytes };
        }

        if (starts.Count != 1 || ends.Count != 1 || ends[0] < starts[0])
        {
            return Skipped(path, "markers_broken", null, bytes);
        }

        var inside = string.Join('\n', lines[(starts[0] + 1)..ends[0]]);
        if (inside.TrimEnd('\n') == block.TrimEnd('\n'))
        {
            return new PlannedFile(path, FileAction.Unchanged, null) { Before = bytes };
        }

        if (!force)
        {
            return Skipped(path, "edited", null, bytes);
        }

        var replaced = lines[..(starts[0] + 1)].Concat(block.TrimEnd('\n').Split('\n')).Concat(lines[ends[0]..]);
        return new PlannedFile(path, FileAction.Replace, FilePlan.Utf8(string.Join(newline, replaced))) { Before = bytes };
    }

    /// <summary><c>CLAUDE.md</c>, so Claude Code reads <c>AGENTS.md</c> (AC-17).</summary>
    public static PlannedFile PlanClaudeMd(string root, bool force, List<string> notices)
    {
        var path = "CLAUDE.md";
        var full = FilePlan.FullPath(root, path);
        var look = FilePlan.Look(full);
        if (look.Link)
        {
            return Skipped(path, "link", null);
        }

        if (!look.Exists)
        {
            return new PlannedFile(path, FileAction.Create, FilePlan.Utf8(ClaudeFile));
        }

        if (!look.IsFile)
        {
            return Skipped(path, "no_import", null);
        }

        var bytes = look.Bytes!;
        var text = Encoding.UTF8.GetString(bytes);
        if (text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Any(l => l.Trim() == ClaudeImport))
        {
            return new PlannedFile(path, FileAction.Unchanged, null) { Before = bytes };
        }

        if (!force)
        {
            notices.Add("Add a line @AGENTS.md to CLAUDE.md so Claude Code reads AGENTS.md.");
            return Skipped(path, "no_import", null, bytes);
        }

        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var builder = new StringBuilder(text);
        if (text.Length > 0 && !text.EndsWith('\n'))
        {
            builder.Append(newline);
        }

        builder.Append(newline).Append(ClaudeImport).Append(newline);
        return new PlannedFile(path, FileAction.Update, FilePlan.Utf8(builder.ToString())) { Before = bytes };
    }

    /// <summary>The <c>"orvano"</c> entry under its key, as a person would paste it.</summary>
    public static string ManualJson(string key, JsonObject entry) =>
        Serialize(new JsonObject { [key] = new JsonObject { ["orvano"] = entry.DeepClone() } }, new JsonStyle("  ", "\n", false));

    private static bool NamesAgents(JsonNode? names) => names switch
    {
        JsonValue value when value.TryGetValue<string>(out var one) => one == "AGENTS.md",
        JsonArray list => list.Any(n => n is JsonValue v && v.TryGetValue<string>(out var name) && name == "AGENTS.md"),
        _ => false,
    };

    private static PlannedFile Skipped(string path, string reason, string? manual, byte[]? before = null) =>
        new(path, FileAction.Skip, null, reason) { Manual = manual, Before = before };

    private static string Serialize(JsonNode node, JsonStyle style)
    {
        var options = new JsonWriterOptions
        {
            Indented = true,
            IndentCharacter = style.Indent[0],
            IndentSize = style.Indent.Length,
            NewLine = style.NewLine,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, options))
        {
            node.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray()) + style.NewLine;
    }

    /// <summary>A JSON file's own style, kept when <c>init</c> writes it back (AC-15).</summary>
    private sealed record JsonStyle(string Indent, string NewLine, bool Bom)
    {
        private static readonly byte[] BomBytes = [0xEF, 0xBB, 0xBF];

        public static JsonStyle Of(byte[] bytes)
        {
            var bom = bytes.AsSpan().StartsWith(BomBytes);
            var text = Encoding.UTF8.GetString(bom ? bytes[3..] : bytes);
            var newline = text.IndexOf('\n', StringComparison.Ordinal) is var at and > 0 && text[at - 1] == '\r' ? "\r\n" : "\n";
            var indent = "  ";
            foreach (var line in text.Split('\n').Skip(1))
            {
                if (line.StartsWith('\t'))
                {
                    indent = "\t";
                    break;
                }

                var spaces = line.Length - line.TrimStart(' ').Length;
                if (spaces > 0)
                {
                    indent = spaces == 4 ? "    " : "  ";
                    break;
                }
            }

            return new JsonStyle(indent, newline, bom);
        }

        public string Text(byte[] bytes) => Encoding.UTF8.GetString(Bom ? bytes[3..] : bytes);

        public byte[] Bytes(string text) => Bom ? [.. BomBytes, .. FilePlan.Utf8(text)] : FilePlan.Utf8(text);
    }
}
