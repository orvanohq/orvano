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
        var json = new SkillInstallJson(
            result.Root,
            result.Version,
            [.. result.Agents.Select(a => SkillAgents.Of(a).Id)],
            [.. result.Files.Select(f => new SkillFileJson(f.Path, f.Skill, f.Action.ToString().ToLowerInvariant(), f.Reason))]);
        context.Output.Result(json, CliJsonContext.Default.SkillInstallJson, text =>
        {
            if (result.NothingInstalled)
            {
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
        });

        var failed = result.Failed.Select(f => f.Reason is null ? f.Path : $"{f.Path} ({f.Reason})").ToList();
        if (failed.Count > 0)
        {
            throw CliErrors.WriteFailed(failed);
        }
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
