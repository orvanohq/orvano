using Orvano.Modules.Ai.Docs;
using Orvano.Wire.Skills;

namespace Orvano.UnitTests.Skills;

/// <summary>Spec 0078, AC-1 to AC-5, AC-8 and AC-9: the skills folder, its format rules and the pack built into the server.</summary>
public sealed class SkillPackTests
{
    private static readonly string[] Names =
    [
        "orvano-auth-flutter",
        "orvano-auth-nextjs",
        "orvano-debugging",
        "orvano-deploy-site",
        "orvano-email",
        "orvano-functions",
        "orvano-permissions",
        "orvano-quickstart",
        "orvano-realtime",
        "orvano-schema-design",
        "orvano-storage-uploads",
    ];

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Orvano.slnx")))
        {
            directory = directory.Parent;
        }

        return directory!.FullName;
    }

    private static string SkillsRoot => Path.Combine(RepoRoot(), "skills");

    private static string? RealSample(string path)
    {
        var file = Path.Combine(RepoRoot(), "website", "samples", path);
        return File.Exists(file) ? File.ReadAllText(file) : null;
    }

    // covers: AC-1
    [Fact]
    public void The_folder_holds_the_eleven_skills_a_readme_and_a_license()
    {
        var folders = Directory.GetDirectories(SkillsRoot).Select(Path.GetFileName).Order(StringComparer.Ordinal);
        Assert.Equal(Names, folders);
        Assert.All(Names, name => Assert.Equal(["SKILL.md"], Directory.GetFileSystemEntries(Path.Combine(SkillsRoot, name)).Select(Path.GetFileName)));
        Assert.Equal(["LICENSE", "README.md"], Directory.GetFiles(SkillsRoot).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.StartsWith("MIT License", File.ReadAllText(Path.Combine(SkillsRoot, "LICENSE")), StringComparison.Ordinal);
        Assert.Equal(File.ReadAllText(Path.Combine(RepoRoot(), "cli", "LICENSE")), File.ReadAllText(Path.Combine(SkillsRoot, "LICENSE")));
        Assert.Contains("takes no pull requests", File.ReadAllText(Path.Combine(SkillsRoot, "README.md")), StringComparison.Ordinal);
    }

    // covers: AC-2, AC-3, AC-4, AC-5
    [Fact]
    public void Every_skill_follows_the_format_and_shows_only_compiled_samples()
    {
        var problems = Names.SelectMany(name =>
            SkillLint.Check(name, File.ReadAllText(Path.Combine(SkillsRoot, name, "SKILL.md")), RealSample)).ToList();
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    // covers: AC-8, AC-9
    [Fact]
    public void The_server_pack_equals_the_folder_byte_for_byte()
    {
        var pack = SkillPack.FromAssembly(typeof(DocsPack).Assembly);
        Assert.Equal(Names, pack.Skills.Select(s => s.Name));
        Assert.All(pack.Skills, skill =>
        {
            Assert.Equal(File.ReadAllText(Path.Combine(SkillsRoot, skill.Name, "SKILL.md")), skill.Markdown);
            Assert.StartsWith("Use when ", skill.Description, StringComparison.Ordinal);
            Assert.Same(skill, pack.Find(skill.Name));
        });
        Assert.Null(pack.Find("orvano-missing"));
        Assert.Null(pack.Find(null));
    }

    // covers: AC-8
    [Fact]
    public void The_reader_sorts_ignores_other_files_and_refuses_a_name_off_its_folder()
    {
        var pack = SkillPack.FromFiles(new Dictionary<string, string>
        {
            ["orvano-b/SKILL.md"] = "﻿---\r\nname: orvano-b\r\ndescription: \"Use when b.\"\r\n---\r\nBody\r\n",
            ["orvano-a/SKILL.md"] = "---\nname: orvano-a\ndescription: Use when a.\n---\n",
            ["orvano-a/notes.md"] = "ignored",
            ["README.md"] = "ignored",
        });
        Assert.Equal(["orvano-a", "orvano-b"], pack.Skills.Select(s => s.Name));
        Assert.Equal("Use when b.", pack.Find("orvano-b")!.Description);
        Assert.Equal("---\nname: orvano-b\ndescription: \"Use when b.\"\n---\nBody\n", pack.Find("orvano-b")!.Markdown);

        Assert.Throws<InvalidOperationException>(() => SkillPack.FromFiles(new Dictionary<string, string> { ["orvano-a/SKILL.md"] = "---\nname: orvano-b\n---\n" }));
        Assert.Throws<InvalidOperationException>(() => SkillPack.FromFiles(new Dictionary<string, string> { ["orvano-a/SKILL.md"] = "no front matter\n" }));
        Assert.Throws<InvalidOperationException>(() => SkillPack.FromFiles(new Dictionary<string, string> { ["Orvano_A/SKILL.md"] = "---\nname: Orvano_A\n---\n" }));
    }

    // covers: AC-2
    [Theory]
    [InlineData("orvano-a", true)]
    [InlineData("orvano-auth-nextjs", true)]
    [InlineData("orvano-", false)]
    [InlineData("orvano--a", false)]
    [InlineData("orvano-A", false)]
    [InlineData("other-a", false)]
    [InlineData("orvano-a/../b", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void The_name_grammar(string? name, bool valid) => Assert.Equal(valid, SkillNames.IsValid(name));

    [Fact]
    public void A_name_over_64_characters_is_refused() =>
        Assert.False(SkillNames.IsValid("orvano-" + new string('a', 58)));

    private const string Good = """
        ---
        name: orvano-x
        description: Use when you test the rules.
        license: MIT
        compatibility: Needs an Orvano server, CLI and SDKs from the same release. An installed copy names that release in metadata.orvano-version.
        ---

        # X

        ## When to use

        Text with `orvano.json` and `client.db`.

        ## SDK calls

        <!-- sample: typescript/a.ts -->
        ```ts
        const client = make();
        client.db.from("notes");
        ```

        ```bash
        orvano login
        ```

        ## Common mistakes

        - One.

        ## Before you finish

        - [ ] One.
        - [ ] Two.

        - [ ] Three.

        """;

    private static readonly Dictionary<string, string> FixtureSamples = new(StringComparer.Ordinal)
    {
        ["typescript/a.ts"] = "const client = make();\r\nclient.db.from(\"notes\");\n",
        ["typescript/b.tsx"] = "const b = 1;\n",
        ["cli/a.ts"] = "x\n",
        ["typescript/orvano-types.ts"] = "x\n",
    };

    private static IReadOnlyList<string> Lint(string text) => SkillLint.Check("orvano-x", text, FixtureSamples.GetValueOrDefault);

    // covers: AC-2, AC-3, AC-4, AC-5
    [Fact]
    public void A_good_fixture_passes() => Assert.Empty(Lint(Good));

    // covers: AC-2, AC-3, AC-4, AC-5
    [Theory]
    [InlineData("name: orvano-x\n", "name: orvano-y\n", ":2 name must equal the folder name")]
    [InlineData("description: Use when you test the rules.", "description: Test the rules.", ":3 description must be one plain line")]
    [InlineData("license: MIT", "license: Apache-2.0", ":4 license must be MIT")]
    [InlineData("license: MIT\n", "license: MIT\nmetadata: x\n", ":2 front matter must hold exactly")]
    [InlineData("compatibility: Needs", "compatibility: Wants", ":5 compatibility must be")]
    [InlineData("## Common mistakes", "## Mistakes", "## Common mistakes is missing or out of order")]
    [InlineData("- [ ] Three.", "Three.", "holds only - [ ] items")]
    [InlineData("- [ ] Three.", "", "needs at least three - [ ] items")]
    [InlineData("client.db.from(\"notes\");\n```", "client.db.from(\"tasks\");\n```", ":17 has a block that differs from website/samples/typescript/a.ts. Copy website/samples/typescript/a.ts into the block.")]
    [InlineData("<!-- sample: typescript/a.ts -->\n", "", ":16 has a ts block with no sample marker")]
    [InlineData("typescript/a.ts -->", "typescript/gone.ts -->", ":16 names website/samples/typescript/gone.ts, which does not exist")]
    [InlineData("typescript/a.ts -->", "cli/a.ts -->", "which a skill may not show")]
    [InlineData("typescript/a.ts -->", "typescript/orvano-types.ts -->", "which a skill may not show")]
    [InlineData("typescript/a.ts -->", "typescript/b.tsx -->", "The extension gives the language")]
    [InlineData("```bash", "```", ":22 has a code block with no language")]
    [InlineData("```bash", "```python", "is not on the inline list")]
    [InlineData("```bash", "<!-- sample: typescript/a.ts -->\n```bash", "has a sample marker above a bash block")]
    [InlineData("## Common mistakes", "<!-- sample: typescript/a.ts -->\n\n## Common mistakes", "has a sample marker not followed by a code block")]
    [InlineData("`client.db`", "`client.db.from(\"notes\")`", "with a parenthesis")]
    [InlineData("`client.db`", "`client.storage`", "names `client.storage`, which no sample this skill shows contains")]
    [InlineData("- [ ] Three.\n", "- [ ] Three.\n\n", "must end with exactly one newline")]
    public void A_broken_fixture_fails_naming_the_line_and_the_fix(string find, string replace, string message)
    {
        Assert.Contains(find, Good, StringComparison.Ordinal);
        var problems = Lint(Good.Replace(find, replace, StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains(message, StringComparison.Ordinal) && p.StartsWith("skills/orvano-x/SKILL.md:", StringComparison.Ordinal));
    }

    // covers: AC-3
    [Fact]
    public void Size_line_endings_and_front_matter_are_checked()
    {
        Assert.Contains(Lint(Good.Replace("\n", "\r\n", StringComparison.Ordinal)), p => p.Contains("\\r line endings", StringComparison.Ordinal));
        Assert.Contains(Lint("﻿" + Good), p => p.Contains("byte order mark", StringComparison.Ordinal));
        Assert.Contains(Lint(Good + string.Concat(Enumerable.Repeat("- [ ] More.\n", 500))), p => p.Contains("over 500 lines", StringComparison.Ordinal));
        Assert.Contains(Lint("# No front matter\n"), p => p.Contains("has no front matter", StringComparison.Ordinal));
        Assert.Contains(Lint(Good.Replace("Text with", new string('x', 33 * 1024) + " Text with", StringComparison.Ordinal)), p => p.Contains("over 32 KiB", StringComparison.Ordinal));
    }
}
