using System.Text;
using Orvano.Wire.Skills;

namespace Orvano.Cli.Commands.Skills;

/// <summary>Whether a run installs for chosen agents or updates the installs it finds (spec 0078, AC-10, AC-15).</summary>
internal enum SkillInstallMode
{
    Install,
    Update,
}

/// <summary>What happened to one file (spec 0078, AC-16).</summary>
internal enum SkillAction
{
    Installed,
    Updated,
    Unchanged,
    Kept,
    Replaced,
    Removed,
    Failed,
}

/// <summary>One run of the installer.</summary>
/// <param name="Root">The absolute folder to work in.</param>
/// <param name="Agents">The agents given with <c>--agent</c>, or null for none.</param>
/// <param name="Mode">Install or update.</param>
/// <param name="Force">Replace or remove edited files and files Orvano did not write.</param>
/// <param name="DryRun">Work out every outcome, write and delete nothing.</param>
/// <param name="Version">The version to stamp: the CLI's, without a <c>+build</c> suffix.</param>
/// <param name="Pack">The skills; null for the ones built into the CLI.</param>
internal sealed record SkillInstallRequest(
    string Root,
    IReadOnlyList<SkillAgent>? Agents,
    SkillInstallMode Mode,
    bool Force,
    bool DryRun,
    string Version,
    SkillPack? Pack = null);

/// <summary>One file's outcome.</summary>
/// <param name="Path">Relative to the root, with <c>/</c>.</param>
/// <param name="Skill">The skill, or null for the <c>AGENTS.md</c> block.</param>
/// <param name="Action">What happened.</param>
/// <param name="Reason"><c>edited</c> or <c>not_from_orvano</c> for kept, a sentence for failed, else null.</param>
/// <param name="Retired">Whether the skill is one the pack no longer holds (kept or removed).</param>
internal sealed record SkillFileResult(string Path, string? Skill, SkillAction Action, string? Reason, bool Retired = false);

/// <summary>One target folder and every chosen agent that reads it, in table order.</summary>
internal sealed record SkillFolderResult(string Folder, IReadOnlyList<SkillAgent> Agents, int Skills);

/// <summary>The whole run's result; <see cref="SkillOutput"/> prints it.</summary>
internal sealed record SkillInstallResult(
    string Root,
    string Version,
    SkillInstallMode Mode,
    bool DryRun,
    IReadOnlyList<SkillAgent> Agents,
    IReadOnlyList<SkillFolderResult> Folders,
    IReadOnlyList<SkillFileResult> Files)
{
    /// <summary>For an update that found nothing for the <c>--agent</c>s given: each one that reads skills from another agent's folder, with that folder.</summary>
    public IReadOnlyList<(SkillAgent Agent, string Folder)> ReadsElsewhere { get; init; } = [];

    /// <summary>An update that found no install (AC-15).</summary>
    public bool NothingInstalled => Mode == SkillInstallMode.Update && Folders.Count == 0 && Files.Count == 0;

    public IEnumerable<SkillFileResult> Failed => Files.Where(f => f.Action == SkillAction.Failed);
}

/// <summary>
/// The one install and update path (spec 0078, AC-12 to AC-15, AC-17): <c>orvano skills install|update</c> and feature
/// 71's <c>orvano init --agent</c> call <see cref="Run"/>. It writes only <c>&lt;root&gt;/&lt;folder&gt;/&lt;name&gt;/SKILL.md</c>
/// and <c>&lt;root&gt;/AGENTS.md</c>, never prints, never prompts and never reaches the network.
/// </summary>
internal static class SkillInstaller
{
    private static readonly Lazy<SkillPack> Embedded = new(() => SkillPack.FromAssembly(typeof(SkillInstaller).Assembly));

    /// <summary>The skills built into the CLI.</summary>
    public static SkillPack BuiltIn => Embedded.Value;

    public const string AgentsFile = "AGENTS.md";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public static SkillInstallResult Run(SkillInstallRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var pack = request.Pack ?? BuiltIn;
        var root = request.Root;
        IReadOnlyList<SkillAgent> agents;
        IReadOnlyList<(string Folder, IReadOnlyList<SkillAgent> Agents)> folders;
        bool block;
        IReadOnlyList<(SkillAgent, string)> elsewhere = [];
        var files = new List<SkillFileResult>();
        if (request.Mode == SkillInstallMode.Install)
        {
            agents = request.Agents is { Count: > 0 } given ? Ordered(given)
                : SkillAgents.Detect(root) is { Count: > 0 } detected ? detected
                : [SkillAgent.Agents];
            folders = SkillAgents.Folders(root, agents);
            block = agents.Contains(SkillAgent.Agents);
        }
        else
        {
            var narrow = request.Agents is { Count: > 0 } given ? Ordered(given) : null;
            var looked = SkillAgents.Table
                .Where(d => narrow is null || narrow.Contains(d.Agent))
                .GroupBy(d => d.Folder)
                .Select(g => (Agents: g.Select(d => d.Agent).ToList(), Look: Look(root, g.Key)))
                .ToList();
            var found = looked.Where(f => f.Look.Stamped).SelectMany(f => f.Agents).ToList();

            // A found folder's sync names its own unreadable files; in any other folder they are named here (AC-13).
            files.AddRange(looked.Where(f => !f.Look.Stamped).SelectMany(f => f.Look.Unreadable));
            block = narrow is null || narrow.Contains(SkillAgent.Agents);
            if (block)
            {
                block = HasBlock(root, out var unreadable);
                if (unreadable is not null)
                {
                    files.Add(unreadable);
                }
            }

            if (block && !found.Contains(SkillAgent.Agents))
            {
                found.Add(SkillAgent.Agents);
            }

            agents = Ordered(found);

            // The block alone never creates .agents/skills/ (AC-15).
            var folderAgents = agents.Where(a => a != SkillAgent.Agents || Look(root, SkillAgents.AgentsFolder).Stamped).ToList();
            folders = SkillAgents.Folders(root, folderAgents, ownOnly: true);
            elsewhere = [.. (narrow ?? []).Except(found)
                .Select(a => (Agent: a, Folder: SkillAgents.AlsoReads(a).FirstOrDefault(f => Look(root, f).Stamped)))
                .Where(a => a.Folder is not null)
                .Select(a => (a.Agent, a.Folder!))];
        }

        foreach (var (folder, _) in folders)
        {
            SyncFolder(root, folder, pack, request, files);
        }

        if (block)
        {
            files.Add(SyncBlock(root, pack, request));
        }

        var summaries = folders.Select(f => new SkillFolderResult(f.Folder, f.Agents, pack.Skills.Count)).ToList();
        if (block && !summaries.Any(s => s.Agents.Contains(SkillAgent.Agents)))
        {
            summaries.Add(new SkillFolderResult(AgentsFile, [SkillAgent.Agents], pack.Skills.Count));
        }

        return new SkillInstallResult(root, request.Version, request.Mode, request.DryRun, agents, summaries, files) { ReadsElsewhere = elsewhere };
    }

    private static List<SkillAgent> Ordered(IEnumerable<SkillAgent> agents) => [.. agents.Distinct().Order()];

    /// <summary>Whether <paramref name="folder"/> holds an <c>orvano-*/SKILL.md</c> with a valid stamp, and the files there that could not be read.</summary>
    private static (bool Stamped, IReadOnlyList<SkillFileResult> Unreadable) Look(string root, string folder)
    {
        var unreadable = new List<SkillFileResult>();
        var stamped = false;
        try
        {
            var full = Path.Combine(root, folder);
            foreach (var skill in Directory.Exists(full) ? Directory.EnumerateDirectories(full, "orvano-*").Order(StringComparer.Ordinal) : Enumerable.Empty<string>())
            {
                var path = Path.Combine(skill, SkillPack.FileName);
                try
                {
                    stamped |= File.Exists(path) && SkillStamp.Read(File.ReadAllText(path)).Valid;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    var name = Path.GetFileName(skill);
                    unreadable.Add(new SkillFileResult($"{folder}{name}/{SkillPack.FileName}", name, SkillAction.Failed, e.Message));
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            unreadable.Add(new SkillFileResult(folder, null, SkillAction.Failed, e.Message));
        }

        return (stamped, unreadable);
    }

    private static bool HasBlock(string root, out SkillFileResult? unreadable)
    {
        unreadable = null;
        var path = Path.Combine(root, AgentsFile);
        try
        {
            return File.Exists(path) && AgentsBlock.Locate(File.ReadAllText(path)).Shape != BlockShape.Missing;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            unreadable = new SkillFileResult(AgentsFile, null, SkillAction.Failed, e.Message);
            return false;
        }
    }

    private static void SyncFolder(string root, string folder, SkillPack pack, SkillInstallRequest request, List<SkillFileResult> files)
    {
        foreach (var skill in pack.Skills)
        {
            var relative = $"{folder}{skill.Name}/{SkillPack.FileName}";
            files.Add(SyncSkill(Path.Combine(root, relative), relative, skill, request));
        }

        var full = Path.Combine(root, folder);
        IEnumerable<string> leftovers;
        try
        {
            leftovers = Directory.Exists(full)
                ? [.. Directory.EnumerateDirectories(full, "orvano-*").Select(Path.GetFileName).OfType<string>()
                    .Where(n => SkillNames.IsValid(n) && pack.Find(n) is null).Order(StringComparer.Ordinal)]
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            files.Add(new SkillFileResult(folder, null, SkillAction.Failed, e.Message));
            return;
        }

        foreach (var name in leftovers)
        {
            var relative = $"{folder}{name}/{SkillPack.FileName}";
            if (RemoveSkill(Path.Combine(root, relative), relative, name, request) is { } result)
            {
                files.Add(result);
            }
        }
    }

    private static SkillFileResult SyncSkill(string path, string relative, Skill skill, SkillInstallRequest request)
    {
        try
        {
            if (Directory.Exists(path))
            {
                return new SkillFileResult(relative, skill.Name, SkillAction.Failed, "a folder stands where the file goes");
            }

            var desired = SkillStamp.Apply(skill.Markdown, request.Version);
            if (!File.Exists(path))
            {
                return Write(path, desired, new SkillFileResult(relative, skill.Name, SkillAction.Installed, null), request.DryRun);
            }

            var current = SkillPack.Normalize(File.ReadAllText(path));
            var stamp = SkillStamp.Read(current);
            if (stamp is { Valid: true, Edited: false })
            {
                return current == desired
                    ? new SkillFileResult(relative, skill.Name, SkillAction.Unchanged, null)
                    : Write(path, desired, new SkillFileResult(relative, skill.Name, SkillAction.Updated, null), request.DryRun);
            }

            if (!stamp.Valid && current == skill.Markdown)
            {
                return Write(path, desired, new SkillFileResult(relative, skill.Name, SkillAction.Updated, null), request.DryRun);
            }

            var reason = stamp.Valid ? "edited" : "not_from_orvano";
            return request.Force
                ? Write(path, desired, new SkillFileResult(relative, skill.Name, SkillAction.Replaced, null), request.DryRun)
                : new SkillFileResult(relative, skill.Name, SkillAction.Kept, reason);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new SkillFileResult(relative, skill.Name, SkillAction.Failed, e.Message);
        }
    }

    private static SkillFileResult? RemoveSkill(string path, string relative, string name, SkillInstallRequest request)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var stamp = SkillStamp.Read(File.ReadAllText(path));
            if (!stamp.Valid)
            {
                return null;
            }

            if (stamp.Edited && !request.Force)
            {
                return new SkillFileResult(relative, name, SkillAction.Kept, "edited", Retired: true);
            }

            if (!request.DryRun)
            {
                File.Delete(path);
                var folder = new DirectoryInfo(Path.GetDirectoryName(path)!);
                if (folder.LinkTarget is null && !folder.EnumerateFileSystemInfos().Any())
                {
                    folder.Delete();
                }
            }

            return new SkillFileResult(relative, name, SkillAction.Removed, null, Retired: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new SkillFileResult(relative, name, SkillAction.Failed, e.Message);
        }
    }

    private static SkillFileResult SyncBlock(string root, SkillPack pack, SkillInstallRequest request)
    {
        var path = Path.Combine(root, AgentsFile);
        try
        {
            if (Directory.Exists(path))
            {
                return new SkillFileResult(AgentsFile, null, SkillAction.Failed, "a folder stands where the file goes");
            }

            var block = AgentsBlock.Build(pack, request.Version);
            if (!File.Exists(path))
            {
                return Write(path, block, new SkillFileResult(AgentsFile, null, SkillAction.Installed, null), request.DryRun);
            }

            var raw = File.ReadAllText(path);
            var place = AgentsBlock.Locate(raw);
            switch (place.Shape)
            {
                case BlockShape.Missing:
                    var separator = raw.Length == 0 ? "" : raw.EndsWith('\n') ? "\n" : "\n\n";
                    return Write(path, raw + separator + block, new SkillFileResult(AgentsFile, null, SkillAction.Installed, null), request.DryRun);
                case BlockShape.Present when !place.Edited:
                    return place.Current + AgentsBlock.EndLine + "\n" == block
                        ? new SkillFileResult(AgentsFile, null, SkillAction.Unchanged, null)
                        : Write(path, Splice(raw, place, block), new SkillFileResult(AgentsFile, null, SkillAction.Updated, null), request.DryRun);
                default:
                    return request.Force
                        ? Write(path, Splice(raw, place, block), new SkillFileResult(AgentsFile, null, SkillAction.Replaced, null), request.DryRun)
                        : new SkillFileResult(AgentsFile, null, SkillAction.Kept, "edited");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new SkillFileResult(AgentsFile, null, SkillAction.Failed, e.Message);
        }
    }

    /// <summary>The raw text with the block's place replaced; a block that ran to the end of a file with no final line break keeps none after it.</summary>
    private static string Splice(string raw, BlockPlace place, string block) => raw[..place.Start] + block + raw[place.End..];

    /// <summary>
    /// Writes <paramref name="text"/> to <paramref name="path"/>'s final target (a symlinked file is written through):
    /// a new temporary file beside the target, then a rename over it. Nothing happens in a dry run.
    /// </summary>
    private static SkillFileResult Write(string path, string text, SkillFileResult result, bool dryRun)
    {
        if (dryRun)
        {
            return result;
        }

        var target = path;
        if (new FileInfo(path).LinkTarget is not null && File.ResolveLinkTarget(path, returnFinalTarget: true) is { } final)
        {
            target = final.FullName;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            // A name of its own that must not exist yet, so the write never lands in a file or link that is already there.
            using (var writer = new StreamWriter(new FileStream(temporary, FileMode.CreateNew, FileAccess.Write), Utf8))
            {
                writer.Write(text);
            }

            File.Move(temporary, target, overwrite: true);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }

        return result;
    }
}
