using System.Text.Json.Nodes;

namespace Orvano.Cli.Commands.Init;

/// <summary>
/// The one seam between <c>orvano init --agent</c> and feature 70's skills pack (spec 0079, AC-13 and AC-18). Until
/// feature 70's installer lands (spec 0078, <c>SkillAgents.Detect</c> and <c>SkillInstaller.Run</c>), detection reads the
/// same markers as spec 0078's destinations table and the install is reported as not yet available: <c>init</c> holds no
/// copy of any skill and no installer of its own. Closing this is tracked in the spec 0079 follow up.
/// </summary>
internal static class InitSkills
{
    // Spec 0078's markers for the five editors init writes MCP settings for, in its table order.
    private static readonly (string Editor, string[] Markers)[] Markers =
    [
        ("claude", [".claude", "CLAUDE.md"]),
        ("codex", [".codex"]),
        ("cursor", [".cursor", ".cursorrules"]),
        ("copilot", [".github/copilot-instructions.md", ".github/instructions"]),
        ("gemini", [".gemini", "GEMINI.md"]),
    ];

    /// <summary>The editors with a marker in <paramref name="root"/> (the root only), in table order.</summary>
    public static IReadOnlyList<string> Detect(string root) =>
        [.. Markers.Where(m => m.Markers.Any(marker => Path.Exists(Path.Combine(root, marker)))).Select(m => m.Editor)];

    /// <summary>
    /// Installs the skills for <paramref name="editors"/> plus the <c>AGENTS.md</c> target; answers the result document
    /// for <c>skills</c> and the lines to print, or <see langword="null"/> when there is nothing to install with.
    /// </summary>
    public static (JsonNode? Result, IReadOnlyList<string> Lines) Install(string root, IReadOnlyList<string> editors, bool force, bool dryRun, string version)
    {
        _ = (root, editors, force, dryRun, version);
        return (null, ["Skills are not installed yet: this CLI has no skills pack. A later version installs them with orvano init --agent."]);
    }
}
