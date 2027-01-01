namespace Orvano.Cli.Commands.Skills;

/// <summary>A coding agent the skills can be installed for (spec 0078, "Destinations"), in table order.</summary>
internal enum SkillAgent
{
    Claude,
    Codex,
    Cursor,
    Copilot,
    Gemini,
    Windsurf,
    Agents,
}

/// <summary>One row of the destinations table.</summary>
/// <param name="Agent">The agent.</param>
/// <param name="Id">The <c>--agent</c> value.</param>
/// <param name="Name">The name the summary line prints.</param>
/// <param name="Folder">The skills folder, relative to the root, with <c>/</c> and a final <c>/</c>.</param>
/// <param name="Markers">The files or folders in the root that show the agent is used there.</param>
internal sealed record SkillDestination(SkillAgent Agent, string Id, string Name, string Folder, IReadOnlyList<string> Markers);

/// <summary>
/// The agents, their folders and their markers (spec 0078, AC-10, AC-11), and the root folder an install works in.
/// Feature 71 (<c>orvano init --agent</c>) reuses <see cref="Detect"/>.
/// </summary>
internal static class SkillAgents
{
    public const string ClaudeFolder = ".claude/skills/";
    public const string AgentsFolder = ".agents/skills/";

    /// <summary>The destinations table, in its order.</summary>
    public static readonly IReadOnlyList<SkillDestination> Table =
    [
        new(SkillAgent.Claude, "claude", "Claude Code", ClaudeFolder, [".claude", "CLAUDE.md"]),
        new(SkillAgent.Codex, "codex", "Codex", AgentsFolder, [".codex"]),
        new(SkillAgent.Cursor, "cursor", "Cursor", ".cursor/skills/", [".cursor", ".cursorrules"]),
        new(SkillAgent.Copilot, "copilot", "Copilot", ".github/skills/", [".github/copilot-instructions.md", ".github/instructions"]),
        new(SkillAgent.Gemini, "gemini", "Gemini CLI", ".gemini/skills/", [".gemini", "GEMINI.md"]),
        new(SkillAgent.Windsurf, "windsurf", "Windsurf", ".windsurf/skills/", [".windsurf", ".windsurfrules"]),
        new(SkillAgent.Agents, "agents", "Agents (AGENTS.md)", AgentsFolder, ["AGENTS.md", ".agents"]),
    ];

    /// <summary>Every <c>--agent</c> value, in table order.</summary>
    public static IEnumerable<string> Ids => Table.Select(d => d.Id);

    public static SkillDestination Of(SkillAgent agent) => Table[(int)agent];

    /// <summary>The agent for an <c>--agent</c> value, or null.</summary>
    public static SkillAgent? Parse(string id) => Table.FirstOrDefault(d => d.Id == id)?.Agent;

    /// <summary>Every agent with a marker in <paramref name="root"/> (the root only, never above it), in table order.</summary>
    public static IReadOnlyList<SkillAgent> Detect(string root) =>
        [.. Table.Where(d => d.Markers.Any(m => Path.Exists(Path.Combine(root, m)))).Select(d => d.Agent)];

    /// <summary>
    /// The folder an install works in when no <c>--dir</c> is given (spec 0078, AC-10): the first folder from
    /// <paramref name="workingDirectory"/> upwards holding <c>.orvano/</c>, <c>orvano/</c> or <c>orvano.json</c>, else
    /// the first holding <c>.git</c>, else <paramref name="workingDirectory"/>.
    /// </summary>
    public static string FindRoot(string workingDirectory)
    {
        for (var dir = new DirectoryInfo(workingDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, ".orvano")) || Directory.Exists(Path.Combine(dir.FullName, "orvano"))
                || File.Exists(Path.Combine(dir.FullName, "orvano.json")))
            {
                return dir.FullName;
            }
        }

        for (var dir = new DirectoryInfo(workingDirectory); dir is not null; dir = dir.Parent)
        {
            if (Path.Exists(Path.Combine(dir.FullName, ".git")))
            {
                return dir.FullName;
            }
        }

        return Path.GetFullPath(workingDirectory);
    }

    /// <summary>
    /// The folders the chosen agents write to, each once (AC-11): Codex and Agents share <c>.agents/skills/</c>, Copilot
    /// and Gemini fall back to a folder they also read when it is already a target, and two folders that resolve to one
    /// directory count once. Each folder lists every chosen agent that maps to it, in table order. With
    /// <paramref name="ownOnly"/> no agent falls back: an update syncs each folder it found (AC-15).
    /// </summary>
    public static IReadOnlyList<(string Folder, IReadOnlyList<SkillAgent> Agents)> Folders(string root, IReadOnlyCollection<SkillAgent> agents, bool ownOnly = false)
    {
        var own = agents.Select(a => Of(a).Folder).ToHashSet(StringComparer.Ordinal);
        string FolderOf(SkillAgent agent) => agent switch
        {
            _ when ownOnly => Of(agent).Folder,
            SkillAgent.Copilot when own.Contains(AgentsFolder) => AgentsFolder,
            SkillAgent.Copilot when own.Contains(ClaudeFolder) => ClaudeFolder,
            SkillAgent.Gemini when own.Contains(AgentsFolder) => AgentsFolder,
            _ => Of(agent).Folder,
        };

        var folders = new List<(string Folder, string Real, List<SkillAgent> Agents)>();
        foreach (var agent in Table.Select(d => d.Agent).Where(agents.Contains))
        {
            var folder = FolderOf(agent);
            var real = RealPath(Path.Combine(root, folder));
            var existing = folders.FindIndex(f => f.Folder == folder || string.Equals(f.Real, real, StringComparison.Ordinal));
            if (existing < 0)
            {
                folders.Add((folder, real, [agent]));
            }
            else
            {
                folders[existing].Agents.Add(agent);
            }
        }

        return [.. folders.Select(f => (f.Folder, (IReadOnlyList<SkillAgent>)f.Agents))];
    }

    /// <summary>The folders of other agents that <paramref name="agent"/> reads skills from too, the one it prefers first.</summary>
    public static IReadOnlyList<string> AlsoReads(SkillAgent agent) => agent switch
    {
        SkillAgent.Copilot => [AgentsFolder, ClaudeFolder],
        SkillAgent.Gemini => [AgentsFolder],
        _ => [],
    };

    /// <summary>The path with every symbolic link along it resolved, so two names for one directory compare equal.</summary>
    public static string RealPath(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = Path.GetDirectoryName(full);
        if (parent is null)
        {
            return full;
        }

        var candidate = Path.Combine(RealPath(parent), Path.GetFileName(full));
        try
        {
            var info = new FileInfo(candidate);
            if (info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
            {
                return RealPath(target.FullName);
            }
        }
        catch (IOException)
        {
            // A link loop or an unreadable link: compare by the name as written.
        }

        return candidate;
    }
}
