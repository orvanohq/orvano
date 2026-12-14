using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Skills;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Init;

/// <summary>
/// The one seam between <c>orvano init --agent</c> and feature 70's skills pack (spec 0079, AC-13 and AC-18): the
/// editors come from <see cref="SkillAgents.Detect"/> and the skills from <see cref="SkillInstaller.Run"/>, so
/// <c>init</c> holds no copy of any skill and no installer of its own.
/// </summary>
internal static class InitSkills
{
    /// <summary>The editors <c>init</c> writes MCP settings for, as their <c>--editor</c> values, in table order.</summary>
    public static readonly IReadOnlyList<SkillAgent> Editors = [SkillAgent.Claude, SkillAgent.Codex, SkillAgent.Cursor, SkillAgent.Copilot, SkillAgent.Gemini];

    /// <summary>The editors with a marker in <paramref name="root"/> (the root only), in table order, without <c>Agents</c>.</summary>
    public static IReadOnlyList<string> Detect(string root) =>
        [.. SkillAgents.Detect(root).Where(Editors.Contains).Select(a => SkillAgents.Of(a).Id)];

    /// <summary>
    /// Installs the skills for <paramref name="editors"/> plus the <c>AGENTS.md</c> target; answers the result document
    /// for <c>skills</c>, the lines to print and, when a file could not be written, the error to end <c>init</c> with
    /// after the report.
    /// </summary>
    public static (JsonNode Result, IReadOnlyList<string> Lines, CliException? Failure) Install(
        string root, IReadOnlyList<string> editors, bool force, bool dryRun, string version)
    {
        ArgumentNullException.ThrowIfNull(editors);
        List<SkillAgent> agents = [.. editors.Select(e => SkillAgents.Parse(e) ?? throw new ArgumentException($"Unknown editor {e}.", nameof(editors)))];
        agents.Add(SkillAgent.Agents);
        var result = SkillInstaller.Run(new SkillInstallRequest(root, agents, SkillInstallMode.Install, force, dryRun, version));

        var json = JsonSerializer.SerializeToNode(SkillOutput.ToJson(result), CliJsonContext.Default.SkillInstallJson)!;
        using var text = new StringWriter();
        SkillOutput.WriteText(text, result);
        IReadOnlyList<string> lines = [.. text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r'))];
        return (json, lines, SkillOutput.FailureOf(result));
    }
}
