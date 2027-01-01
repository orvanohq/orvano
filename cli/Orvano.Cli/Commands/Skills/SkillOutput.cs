using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Skills;

/// <summary>
/// Prints a <see cref="SkillInstallResult"/> (spec 0078, AC-16): a line per file that changed or was kept, a summary line
/// per folder, or the JSON document; then <c>cli.write_failed</c> when any file failed (AC-13).
/// </summary>
internal static class SkillOutput
{
    public static void Write(CliContext context, SkillInstallResult result)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(result);
        context.Output.Result(ToJson(result), CliJsonContext.Default.SkillInstallJson, text => WriteText(text, result));
        if (FailureOf(result) is { } failure)
        {
            throw failure;
        }
    }

    /// <summary>The JSON form of <paramref name="result"/> (AC-16), for a command that prints it inside its own document.</summary>
    public static SkillInstallJson ToJson(SkillInstallResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new SkillInstallJson(
            result.Root,
            result.Version,
            [.. result.Agents.Select(a => SkillAgents.Of(a).Id)],
            [.. result.Files.Select(f => new SkillFileJson(f.Path, f.Skill, f.Action.ToString().ToLowerInvariant(), f.Reason))]);
    }

    /// <summary>The text form of <paramref name="result"/> (AC-16): the changed and kept files, then a summary per folder.</summary>
    public static void WriteText(TextWriter text, SkillInstallResult result)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(result);
        foreach (var (agent, folder) in result.ReadsElsewhere)
        {
            var known = SkillAgents.Of(agent);
            text.WriteLine($"{known.Name} reads the skills in {folder}, which --agent {known.Id} does not update. Run orvano skills update.");
        }

        if (result.NothingInstalled)
        {
            if (result.ReadsElsewhere.Count > 0)
            {
                return;
            }

            text.WriteLine($"No Orvano skills are installed in {result.Root}. Run orvano skills install.");
            return;
        }

        foreach (var file in result.Files.Where(f => f.Action != SkillAction.Unchanged))
        {
            text.WriteLine(Line(file, result.DryRun));
        }

        foreach (var folder in result.Folders)
        {
            var names = string.Join(", ", folder.Agents.Select(a => SkillAgents.Of(a).Name));
            var where = folder.Folder == SkillInstaller.AgentsFile ? "the AGENTS.md block" : folder.Folder;
            text.WriteLine($"{(result.DryRun ? "Dry run: " : "")}{names}: {folder.Skills} skills in {where} (orvano {result.Version}).");
        }
    }

    /// <summary><c>cli.write_failed</c> naming every file that failed, or null (AC-13); the caller throws it after printing.</summary>
    public static CliException? FailureOf(SkillInstallResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var failed = result.Failed.Select(f => f.Reason is null ? f.Path : $"{f.Path} ({f.Reason})").ToList();
        return failed.Count > 0 ? CliErrors.WriteFailed(failed) : null;
    }

    /// <summary>One file's text line.</summary>
    public static string Line(SkillFileResult file, bool dryRun)
    {
        ArgumentNullException.ThrowIfNull(file);
        var (done, would) = file.Action switch
        {
            SkillAction.Installed => ("Installed", "install"),
            SkillAction.Updated => ("Updated", "update"),
            SkillAction.Replaced => ("Replaced", "replace"),
            SkillAction.Removed => ("Removed", "remove"),
            SkillAction.Kept => ("Kept", "keep"),
            SkillAction.Failed => ("Could not write", "fail to write"),
            _ => ("Left", "leave"),
        };
        var why = file.Action switch
        {
            SkillAction.Kept when file.Retired => ": you edited it, and Orvano no longer ships it. Run with --force to remove it.",
            SkillAction.Kept when file.Reason == "not_from_orvano" => ": Orvano did not write it. Run with --force to replace it.",
            SkillAction.Kept => ": you edited it. Run with --force to replace it.",
            SkillAction.Failed => $": {file.Reason}.",
            _ => "",
        };
        return dryRun ? $"Dry run: would {would} {file.Path}{why}" : $"{done} {file.Path}{why}";
    }
}
