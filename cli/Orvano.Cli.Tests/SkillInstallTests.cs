using System.Security.Cryptography;
using System.Text;
using Orvano.Cli.Commands.Skills;
using Orvano.Cli.Tests.Support;
using Orvano.Wire.Skills;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano skills install|update</c> (spec 0078, AC-9 to AC-17), in temp folders with no network.</summary>
public sealed class SkillInstallTests : IDisposable
{
    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    private static SkillPack Pack => SkillInstaller.BuiltIn;

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Orvano.slnx")))
        {
            directory = directory.Parent;
        }

        return directory!.FullName;
    }

    private string In(string relative) => Path.Combine(_cli.Work, relative);

    private string Text => _cli.Out.Replace("\r\n", "\n", StringComparison.Ordinal);

    private void Touch(string relative, bool folder)
    {
        var path = In(relative);
        if (folder)
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x\n");
        }
    }

    private string[] InstalledIn(string folder) =>
        Directory.Exists(In(folder)) ? [.. Directory.GetDirectories(In(folder)).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal)] : [];

    private string TreeHash()
    {
        var hash = new StringBuilder();
        foreach (var file in Directory.GetFileSystemEntries(_cli.Work, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            hash.Append(file).Append(File.Exists(file) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))) : "/").Append('\n');
        }

        return hash.ToString();
    }

    // covers: AC-9
    [Fact]
    public void The_embedded_pack_equals_the_skills_folder_byte_for_byte()
    {
        var folder = Path.Combine(RepoRoot(), "skills");
        var names = Directory.GetDirectories(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal);
        Assert.Equal(names, Pack.Skills.Select(s => s.Name));
        Assert.Equal(11, Pack.Skills.Count);
        Assert.All(Pack.Skills, s => Assert.Equal(File.ReadAllText(Path.Combine(folder, s.Name, "SKILL.md")), s.Markdown));
    }

    // covers: AC-10, AC-12, AC-14, AC-16
    [Fact]
    public async Task With_no_marker_it_installs_for_agents_with_stamps_and_the_block()
    {
        Assert.Equal(0, await _cli.RunAsync("skills", "install"));
        Assert.Equal(Pack.Skills.Select(s => s.Name), InstalledIn(".agents/skills"));
        foreach (var skill in Pack.Skills)
        {
            var written = File.ReadAllText(In($".agents/skills/{skill.Name}/SKILL.md"));
            Assert.Equal(SkillStamp.Apply(skill.Markdown, "1.2.3"), written);
            Assert.Equal(new StampState(true, false), SkillStamp.Read(written));
            Assert.Contains("metadata:\n  orvano-version: \"1.2.3\"\n  orvano-digest: \"sha256:", written, StringComparison.Ordinal);
            Assert.DoesNotContain('\r', written);
        }

        var agents = File.ReadAllText(In("AGENTS.md"));
        Assert.StartsWith("<!-- orvano-skills:start version=\"1.2.3\" digest=\"sha256:", agents, StringComparison.Ordinal);
        Assert.EndsWith("<!-- orvano-skills:end -->\n", agents, StringComparison.Ordinal);
        Assert.Contains("- orvano-quickstart: Use when ", agents, StringComparison.Ordinal);
        Assert.Contains("Installed .agents/skills/orvano-realtime/SKILL.md\n", Text, StringComparison.Ordinal);
        Assert.Contains("Installed AGENTS.md\n", Text, StringComparison.Ordinal);
        Assert.EndsWith("Agents (AGENTS.md): 11 skills in .agents/skills/ (orvano 1.2.3).\n", Text, StringComparison.Ordinal);
        Assert.False(Directory.Exists(In(".claude")));

        // A second run changes nothing and prints only the summary.
        var before = TreeHash();
        Assert.Equal(0, await _cli.RunAsync("skills", "install"));
        Assert.Equal(before, TreeHash());
        Assert.Equal("Agents (AGENTS.md): 11 skills in .agents/skills/ (orvano 1.2.3).\n", Text);
    }

    // covers: AC-10, AC-11
    [Theory]
    [InlineData("CLAUDE.md", false, ".claude/skills")]
    [InlineData(".claude", true, ".claude/skills")]
    [InlineData(".codex", true, ".agents/skills")]
    [InlineData(".cursor", true, ".cursor/skills")]
    [InlineData(".cursorrules", false, ".cursor/skills")]
    [InlineData(".github/copilot-instructions.md", false, ".github/skills")]
    [InlineData(".github/instructions", true, ".github/skills")]
    [InlineData("GEMINI.md", false, ".gemini/skills")]
    [InlineData(".windsurf", true, ".windsurf/skills")]
    [InlineData(".windsurfrules", false, ".windsurf/skills")]
    [InlineData(".agents", true, ".agents/skills")]
    public async Task A_marker_picks_its_agents_folder(string marker, bool folder, string expected)
    {
        Touch(marker, folder);
        Assert.Equal(0, await _cli.RunAsync("skills", "install"));
        Assert.Equal(11, InstalledIn(expected).Length);
        Assert.Equal(expected == ".agents/skills" && marker == ".agents", File.Exists(In("AGENTS.md")));
        foreach (var other in SkillAgents.Table.Select(d => d.Folder.TrimEnd('/')).Distinct().Where(f => f != expected))
        {
            Assert.Empty(InstalledIn(other));
        }
    }

    // covers: AC-11, AC-16
    [Fact]
    public async Task Codex_and_agents_share_a_folder_and_copilot_and_gemini_use_a_folder_they_read()
    {
        Assert.Equal(0, await _cli.RunAsync("skills", "install", "--agent", "agents", "--agent", "codex", "--agent", "gemini", "--agent", "copilot", "--agent", "claude", "--json"));
        Assert.Equal(["claude", "codex", "copilot", "gemini", "agents"], _cli.OutJson["agents"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Equal(11, InstalledIn(".claude/skills").Length);
        Assert.Equal(11, InstalledIn(".agents/skills").Length);
        Assert.False(Directory.Exists(In(".github")));
        Assert.False(Directory.Exists(In(".gemini")));
        Assert.Equal(23, _cli.OutJson["files"]!.AsArray().Count);

        Assert.Equal(0, await _cli.RunAsync("skills", "install", "--agent", "agents", "--agent", "codex", "--agent", "gemini", "--agent", "copilot", "--agent", "claude"));
        Assert.Equal(
            "Claude Code: 11 skills in .claude/skills/ (orvano 1.2.3).\nCodex, Copilot, Gemini CLI, Agents (AGENTS.md): 11 skills in .agents/skills/ (orvano 1.2.3).\n",
            Text);
    }

    // covers: AC-11, AC-12
    [Fact]
    public async Task A_symlinked_folder_is_written_once_through_the_link()
    {
        Directory.CreateDirectory(In(".claude/skills"));
        Directory.CreateDirectory(In(".agents"));
        Directory.CreateSymbolicLink(In(".agents/skills"), In(".claude/skills"));
        File.WriteAllText(In("CLAUDE.md"), "# Notes\n");
        File.CreateSymbolicLink(In("AGENTS.md"), In("CLAUDE.md"));

        Assert.Equal(0, await _cli.RunAsync("skills", "install", "--agent", "claude", "--agent", "agents", "--json"));
        Assert.Equal(12, _cli.OutJson["files"]!.AsArray().Count);
        Assert.Equal(11, Directory.GetDirectories(In(".claude/skills")).Length);
        Assert.NotNull(new FileInfo(In("AGENTS.md")).LinkTarget);
        Assert.StartsWith("# Notes\n\n<!-- orvano-skills:start", File.ReadAllText(In("CLAUDE.md")), StringComparison.Ordinal);
    }

    // covers: AC-10
    [Fact]
    public async Task An_unknown_agent_is_a_usage_error_and_a_missing_dir_is_invalid()
    {
        Assert.Equal(2, await _cli.RunAsync("skills", "install", "--agent", "vim", "--json"));
        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal(6, await _cli.RunAsync("skills", "install", "--dir", "nowhere", "--json"));
        Assert.Equal("cli.input_invalid", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(Directory.GetFileSystemEntries(_cli.Work));
    }

    // covers: AC-10
    [Fact]
    public async Task The_root_is_the_project_folder_else_the_git_root_else_dir()
    {
        Directory.CreateDirectory(In("repo/.git"));
        Directory.CreateDirectory(In("repo/app/src"));
        Assert.Equal(Path.GetFullPath(In("repo")), SkillAgents.FindRoot(In("repo/app/src")));
        File.WriteAllText(In("repo/app/orvano.json"), "{}");
        Assert.Equal(Path.GetFullPath(In("repo/app")), SkillAgents.FindRoot(In("repo/app/src")));

        Assert.Equal(0, await _cli.RunAsync("skills", "install", "--dir", "repo/app/src", "--agent", "cursor"));
        Assert.Equal(11, InstalledIn("repo/app/src/.cursor/skills").Length);
    }

    // covers: AC-13, AC-15, AC-16
    [Fact]
    public async Task Update_keeps_edits_refreshes_the_rest_removes_retired_skills_and_force_replaces()
    {
        Assert.Equal(0, await _cli.RunAsync("skills", "install", "--agent", "claude"));
        var edited = In(".claude/skills/orvano-email/SKILL.md");
        File.AppendAllText(edited, "My own note.\n");
        var stale = In(".claude/skills/orvano-realtime/SKILL.md");
        File.WriteAllText(stale, SkillStamp.Apply(Pack.Find("orvano-realtime")!.Markdown, "1.0.0"));
        var retired = In(".claude/skills/orvano-old/SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(retired)!);
        File.WriteAllText(retired, SkillStamp.Apply("---\nname: orvano-old\ndescription: Use when old.\n---\n", "1.0.0"));
        var retiredEdited = In(".claude/skills/orvano-older/SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(retiredEdited)!);
        File.WriteAllText(retiredEdited, SkillStamp.Apply("---\nname: orvano-older\ndescription: Use when older.\n---\n", "1.0.0") + "Mine.\n");
        var foreign = In(".claude/skills/orvano-mine/SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        File.WriteAllText(foreign, "---\nname: orvano-mine\n---\n");

        Assert.Equal(0, await _cli.RunAsync("skills", "update"));
        Assert.Equal(
            "Kept .claude/skills/orvano-email/SKILL.md: you edited it. Run with --force to replace it.\n"
            + "Updated .claude/skills/orvano-realtime/SKILL.md\n"
            + "Removed .claude/skills/orvano-old/SKILL.md\n"
            + "Kept .claude/skills/orvano-older/SKILL.md: you edited it, and Orvano no longer ships it. Run with --force to remove it.\n"
            + "Claude Code: 11 skills in .claude/skills/ (orvano 1.2.3).\n",
            Text);
        Assert.EndsWith("My own note.\n", File.ReadAllText(edited), StringComparison.Ordinal);
        Assert.Contains("orvano-version: \"1.2.3\"", File.ReadAllText(stale), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.GetDirectoryName(retired)));
        Assert.True(File.Exists(retiredEdited));
        Assert.Equal("---\nname: orvano-mine\n---\n", File.ReadAllText(foreign));
        Assert.False(Directory.Exists(In(".agents")));

        Assert.Equal(0, await _cli.RunAsync("skills", "update", "--force", "--json"));
        var files = _cli.OutJson["files"]!.AsArray();
        Assert.Equal("replaced", files.Single(f => f!["skill"]!.GetValue<string>() == "orvano-email")!["action"]!.GetValue<string>());
        Assert.Equal("removed", files.Single(f => f!["skill"]!.GetValue<string>() == "orvano-older")!["action"]!.GetValue<string>());
        Assert.Equal(SkillStamp.Apply(Pack.Find("orvano-email")!.Markdown, "1.2.3"), File.ReadAllText(edited));
        Assert.False(File.Exists(retiredEdited));
        Assert.True(File.Exists(foreign));
    }

    // covers: AC-13
    [Fact]
    public async Task Unstamped_copies_and_line_endings_follow_the_sync_rules()
    {
        var copy = In(".claude/skills/orvano-quickstart/SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.WriteAllText(copy, "﻿" + Pack.Find("orvano-quickstart")!.Markdown.Replace("\n", "\r\n", StringComparison.Ordinal));
        var other = In(".claude/skills/orvano-email/SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllText(other, "my own email notes\n");

        Assert.Equal(0, await _cli.RunAsync("skills", "install", "--agent", "claude", "--json"));
        var files = _cli.OutJson["files"]!.AsArray();
        Assert.Equal("updated", files.Single(f => f!["skill"]!.GetValue<string>() == "orvano-quickstart")!["action"]!.GetValue<string>());
        var kept = files.Single(f => f!["skill"]!.GetValue<string>() == "orvano-email")!;
        Assert.Equal("kept", kept["action"]!.GetValue<string>());
        Assert.Equal("not_from_orvano", kept["reason"]!.GetValue<string>());
        Assert.Equal(".claude/skills/orvano-email/SKILL.md", kept["path"]!.GetValue<string>());
        Assert.Equal("my own email notes\n", File.ReadAllText(other));

        // A stamped copy saved with \r\n is unchanged, and left as it is.
        var crlf = File.ReadAllText(copy).Replace("\n", "\r\n", StringComparison.Ordinal);
        File.WriteAllText(copy, crlf);
        Assert.Equal(0, await _cli.RunAsync("skills", "install", "--agent", "claude", "--json"));
        Assert.Equal("unchanged", _cli.OutJson["files"]!.AsArray().Single(f => f!["skill"]!.GetValue<string>() == "orvano-quickstart")!["action"]!.GetValue<string>());
        Assert.Equal(crlf, File.ReadAllText(copy));
    }

    // covers: AC-12
    [Fact]
    public void A_stamp_moved_or_doubled_is_no_stamp_and_an_edit_shows()
    {
        var stamped = SkillStamp.Apply(Pack.Skills[0].Markdown, "1.2.3");
        Assert.Equal(new StampState(true, false), SkillStamp.Read(stamped));
        Assert.Equal(new StampState(true, true), SkillStamp.Read(stamped + "x\n"));
        Assert.Equal(new StampState(true, true), SkillStamp.Read(stamped.Replace("1.2.3", "9.9.9", StringComparison.Ordinal)));
        Assert.False(SkillStamp.Read(stamped.Replace("metadata:\n", "metadata:\n  other: x\n", StringComparison.Ordinal)).Valid);
        Assert.False(SkillStamp.Read(stamped.Replace("license: MIT\n", "license: MIT\nmetadata:\n", StringComparison.Ordinal)).Valid);
        Assert.False(SkillStamp.Read(Pack.Skills[0].Markdown).Valid);
        Assert.False(SkillStamp.Read("no front matter").Valid);
    }

    // covers: AC-14
    [Fact]
    public async Task The_block_changes_only_itself_and_broken_markers_are_kept_until_force()
    {
        const string Before = "# Project rules\r\n\r\nUse tabs.\r\n\r\n";
        const string After = "\r\n## More\r\nKeep this.";
        Assert.Equal(0, await _cli.RunAsync("skills", "install", "--agent", "agents"));
        var block = File.ReadAllText(In("AGENTS.md"));
        var old = block.Replace("version=\"1.2.3\"", "version=\"1.0.0\"", StringComparison.Ordinal);
        File.WriteAllText(In("AGENTS.md"), Before + old + After);

        Assert.Equal(0, await _cli.RunAsync("skills", "update", "--json"));
        Assert.Equal("updated", _cli.OutJson["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == "AGENTS.md")!["action"]!.GetValue<string>());
        Assert.Null(_cli.OutJson["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == "AGENTS.md")!["skill"]);
        Assert.Equal(Before + block + After, File.ReadAllText(In("AGENTS.md")));

        // An edit inside the block is kept; two start lines are kept; --force replaces from the first start to the last end.
        File.WriteAllText(In("AGENTS.md"), Before + block.Replace("## Orvano skills", "## My skills", StringComparison.Ordinal) + After);
        Assert.Equal(0, await _cli.RunAsync("skills", "update"));
        Assert.Contains("Kept AGENTS.md: you edited it. Run with --force to replace it.", Text, StringComparison.Ordinal);

        var broken = Before + block + block + After;
        File.WriteAllText(In("AGENTS.md"), broken);
        Assert.Equal(0, await _cli.RunAsync("skills", "update"));
        Assert.Equal(broken, File.ReadAllText(In("AGENTS.md")));
        Assert.Equal(0, await _cli.RunAsync("skills", "update", "--force"));
        Assert.Equal(Before + block + After, File.ReadAllText(In("AGENTS.md")));

        File.WriteAllText(In("AGENTS.md"), Before + "<!-- orvano-skills:start oops -->\nleft open\n");
        Assert.Equal(0, await _cli.RunAsync("skills", "update", "--force"));
        Assert.Equal(Before + block, File.ReadAllText(In("AGENTS.md")));
    }

    // covers: AC-15
    [Fact]
    public async Task Update_with_nothing_installed_says_so_and_the_block_alone_makes_no_folder()
    {
        Assert.Equal(0, await _cli.RunAsync("skills", "update"));
        Assert.Equal($"No Orvano skills are installed in {Path.GetFullPath(_cli.Work)}. Run orvano skills install.\n", Text);
        Assert.Empty(Directory.GetFileSystemEntries(_cli.Work));

        Assert.Equal(0, await _cli.RunAsync("skills", "install", "--agent", "agents"));
        Directory.Delete(In(".agents"), recursive: true);
        File.WriteAllText(In("AGENTS.md"), File.ReadAllText(In("AGENTS.md")).Replace("1.2.3", "1.0.0", StringComparison.Ordinal));
        Assert.Equal(0, await _cli.RunAsync("skills", "update"));
        Assert.Equal("Updated AGENTS.md\nAgents (AGENTS.md): 11 skills in the AGENTS.md block (orvano 1.2.3).\n", Text);
        Assert.False(Directory.Exists(In(".agents")));

        // --agent narrows what update looks at.
        Assert.Equal(0, await _cli.RunAsync("skills", "update", "--agent", "cursor"));
        Assert.StartsWith("No Orvano skills are installed", Text, StringComparison.Ordinal);
    }

    // covers: AC-12
    [Fact]
    public async Task A_write_touches_no_file_beside_the_one_it_writes()
    {
        var outside = Path.Combine(_cli.Home, "notes.txt");
        File.WriteAllText(outside, "mine\n");
        Directory.CreateDirectory(In(".agents/skills/orvano-realtime"));
        File.CreateSymbolicLink(In(".AGENTS.md.orvano-tmp"), outside);
        File.CreateSymbolicLink(In(".agents/skills/orvano-realtime/.SKILL.md.orvano-tmp"), outside);

        Assert.Equal(0, await _cli.RunAsync("skills", "install"));

        Assert.Equal("mine\n", File.ReadAllText(outside));
        Assert.Null(new FileInfo(In("AGENTS.md")).LinkTarget);
        Assert.Null(new FileInfo(In(".agents/skills/orvano-realtime/SKILL.md")).LinkTarget);
        Assert.Equal(outside, new FileInfo(In(".AGENTS.md.orvano-tmp")).LinkTarget);

        // Nothing of its own stays behind.
        Assert.Equal([In(".AGENTS.md.orvano-tmp"), In(".agents"), In("AGENTS.md")], Directory.GetFileSystemEntries(_cli.Work).Order(StringComparer.Ordinal));
    }

    // covers: AC-13, AC-16
    [Fact]
    public async Task A_folder_in_place_of_a_file_fails_after_the_rest_is_written()
    {
        Directory.CreateDirectory(In(".cursor/skills/orvano-email/SKILL.md"));
        Assert.Equal(1, await _cli.RunAsync("skills", "install", "--agent", "cursor"));
        Assert.Contains("Could not write .cursor/skills/orvano-email/SKILL.md: a folder stands where the file goes.", Text, StringComparison.Ordinal);
        Assert.Contains("Installed .cursor/skills/orvano-realtime/SKILL.md", Text, StringComparison.Ordinal);
        Assert.Contains("(cli.write_failed)", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Check the paths are files you can write", _cli.Error, StringComparison.Ordinal);
        Assert.True(File.Exists(In(".cursor/skills/orvano-realtime/SKILL.md")));

        // A dry run finds it too.
        Assert.Equal(1, await _cli.RunAsync("skills", "install", "--agent", "cursor", "--dry-run", "--json"));
        Assert.Equal("cli.write_failed", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal("failed", _cli.OutJson["files"]!.AsArray().Single(f => f!["skill"]!.GetValue<string>() == "orvano-email")!["action"]!.GetValue<string>());
    }

    // covers: AC-16
    [Fact]
    public async Task A_dry_run_touches_nothing_and_says_what_it_would_do()
    {
        File.WriteAllText(In("AGENTS.md"), "# Rules\n");
        var before = TreeHash();
        Assert.Equal(0, await _cli.RunAsync("skills", "install", "--dry-run"));
        Assert.Equal(before, TreeHash());
        Assert.Contains("Dry run: would install .agents/skills/orvano-auth-flutter/SKILL.md\n", Text, StringComparison.Ordinal);
        Assert.Contains("Dry run: would install AGENTS.md\n", Text, StringComparison.Ordinal);

        Assert.Equal(0, await _cli.RunAsync("skills", "install", "--dry-run", "--json"));
        Assert.Equal(before, TreeHash());
        var json = _cli.OutJson;
        Assert.Equal(Path.GetFullPath(_cli.Work), json["root"]!.GetValue<string>());
        Assert.Equal("1.2.3", json["version"]!.GetValue<string>());
        Assert.Equal(["agents"], json["agents"]!.AsArray().Select(a => a!.GetValue<string>()));
        var first = json["files"]!.AsArray()[0]!.AsObject();
        Assert.Equal(["path", "skill", "action", "reason"], first.Select(p => p.Key));
        Assert.Null(first["reason"]);
    }

    // covers: AC-15
    [Fact]
    public async Task Update_syncs_every_folder_that_holds_skills_even_one_another_agent_reads_too()
    {
        Assert.Equal(0, await _cli.RunAsync("skills", "install", "--agent", "copilot"));
        Assert.Equal(0, await _cli.RunAsync("skills", "install", "--agent", "claude"));
        string[] stale = [In(".claude/skills/orvano-email/SKILL.md"), In(".github/skills/orvano-email/SKILL.md")];
        foreach (var file in stale)
        {
            File.WriteAllText(file, SkillStamp.Apply(Pack.Find("orvano-email")!.Markdown, "1.0.0"));
        }

        Assert.Equal(0, await _cli.RunAsync("skills", "update"));

        Assert.Equal(
            "Updated .claude/skills/orvano-email/SKILL.md\n"
            + "Updated .github/skills/orvano-email/SKILL.md\n"
            + "Claude Code: 11 skills in .claude/skills/ (orvano 1.2.3).\n"
            + "Copilot: 11 skills in .github/skills/ (orvano 1.2.3).\n",
            Text);
        Assert.All(stale, f => Assert.Contains("orvano-version: \"1.2.3\"", File.ReadAllText(f), StringComparison.Ordinal));
    }

    // covers: AC-15
    [Theory]
    [InlineData("claude", ".claude/skills/", "copilot", "Copilot")]
    [InlineData("codex", ".agents/skills/", "copilot", "Copilot")]
    [InlineData("codex", ".agents/skills/", "gemini", "Gemini CLI")]
    public async Task Update_for_an_agent_that_reads_another_agents_folder_names_it(string installed, string folder, string asked, string name)
    {
        Assert.Equal(0, await _cli.RunAsync("skills", "install", "--agent", installed));
        var before = TreeHash();

        Assert.Equal(0, await _cli.RunAsync("skills", "update", "--agent", asked));

        Assert.Equal($"{name} reads the skills in {folder}, which --agent {asked} does not update. Run orvano skills update.\n", Text);
        Assert.Equal(before, TreeHash());
    }

    // covers: AC-13, AC-15
    [Fact]
    public async Task Update_reports_a_file_it_cannot_read_and_still_does_the_rest()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        Assert.Equal(0, await _cli.RunAsync("skills", "install", "--agent", "claude"));
        foreach (var skill in Pack.Skills)
        {
            File.WriteAllText(In($".claude/skills/{skill.Name}/SKILL.md"), SkillStamp.Apply(skill.Markdown, "1.0.0"));
            File.SetUnixFileMode(In($".claude/skills/{skill.Name}/SKILL.md"), skill.Name == "orvano-email" ? UnixFileMode.None : UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Assert.Equal(1, await _cli.RunAsync("skills", "update"));
        Assert.Contains("Could not write .claude/skills/orvano-email/SKILL.md: ", Text, StringComparison.Ordinal);
        Assert.Contains("Updated .claude/skills/orvano-realtime/SKILL.md", Text, StringComparison.Ordinal);
        Assert.Contains("(cli.write_failed)", _cli.Error, StringComparison.Ordinal);

        // With nothing else there it is not "nothing installed" either, and no skill is added beside it.
        foreach (var skill in Pack.Skills.Where(s => s.Name != "orvano-email"))
        {
            Directory.Delete(In($".claude/skills/{skill.Name}"), recursive: true);
        }

        Assert.Equal(1, await _cli.RunAsync("skills", "update"));
        Assert.StartsWith("Could not write .claude/skills/orvano-email/SKILL.md: ", Text, StringComparison.Ordinal);
        Assert.Equal(["orvano-email"], InstalledIn(".claude/skills"));

        // A block nobody may read is named too.
        File.SetUnixFileMode(In(".claude/skills/orvano-email/SKILL.md"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(In("AGENTS.md"), "# Rules\n");
        File.SetUnixFileMode(In("AGENTS.md"), UnixFileMode.None);
        Assert.Equal(1, await _cli.RunAsync("skills", "update"));
        Assert.Contains("Could not write AGENTS.md: ", Text, StringComparison.Ordinal);
        Assert.Contains("Updated .claude/skills/orvano-email/SKILL.md", Text, StringComparison.Ordinal);
    }

    // covers: AC-17
    [Fact]
    public void The_entry_point_runs_without_the_command()
    {
        var root = In("app");
        Directory.CreateDirectory(Path.Combine(root, ".cursor"));
        Assert.Equal([SkillAgent.Cursor], SkillAgents.Detect(root));
        var result = SkillInstaller.Run(new SkillInstallRequest(root, null, SkillInstallMode.Install, Force: false, DryRun: false, Version: "2.0.0"));
        Assert.Equal([SkillAgent.Cursor], result.Agents);
        Assert.All(result.Files, f => Assert.Equal(SkillAction.Installed, f.Action));
        Assert.Equal(11, Directory.GetDirectories(Path.Combine(root, ".cursor", "skills")).Length);
        Assert.Equal("", _cli.Out);
    }
}
