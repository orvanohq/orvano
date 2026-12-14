using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orvano.Cli.Commands.Init;
using Orvano.Cli.Core;
using Orvano.Wire.Sandbox;

namespace Orvano.Cli.Tests;

/// <summary>The templates <c>orvano init</c> embeds (spec 0079, *Template layout*, *Placeholders*, AC-8, AC-11, AC-20).</summary>
public sealed partial class ProjectTemplatesTests
{
    private static readonly string Repo = FindRepo();

    private static readonly string[] Folders = ["next", "flutter", "dart", "agent"];

    // Files a build leaves in a template folder, which the binary leaves out (Orvano.Cli.csproj).
    private static readonly string[] BuildOutput = ["node_modules", ".next", ".dart_tool", "build", ".DS_Store", "next-env.d.ts", "pubspec.lock"];

    private static readonly string[] Forbidden =
        ["orvano.json", ".orvano", "orvano", "AGENTS.md", "CLAUDE.md", ".mcp.json", ".cursor", ".vscode", ".codex", ".gemini"];

    private static readonly string[] Lockfiles = ["package-lock.json", "pnpm-lock.yaml", "yarn.lock", "bun.lockb", "pubspec.lock"];

    private static readonly string[] WindowsReserved =
        ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    private static string FindRepo()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Orvano.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("The tests run outside the repo.");
    }

    private static Dictionary<string, byte[]> RepoFiles(string folder)
    {
        var root = Path.Combine(Repo, "templates", folder);
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(f => !f.Split('/').Any(s => BuildOutput.Contains(s) || s.EndsWith(".tsbuildinfo", StringComparison.Ordinal)))
            .ToDictionary(f => f, f => File.ReadAllBytes(Path.Combine(root, f)), StringComparer.Ordinal);
    }

    public static TheoryData<string> Templates => new(ProjectTemplates.Names);

    [Theory]
    [InlineData("next")]
    [InlineData("flutter")]
    [InlineData("dart")]
    [InlineData("agent")]
    public void The_embedded_files_equal_the_repo_folder(string folder)
    {
        var embedded = ProjectTemplates.Files(folder).ToDictionary(f => f.Source, f => f.Bytes, StringComparer.Ordinal);
        var repo = RepoFiles(folder);

        Assert.Equal(repo.Keys.Order(StringComparer.Ordinal), embedded.Keys.Order(StringComparer.Ordinal));
        Assert.All(repo, f => Assert.Equal(f.Value, embedded[f.Key]));
    }

    [Fact]
    public void Every_template_folder_is_a_known_template()
    {
        var folders = Directory.EnumerateDirectories(Path.Combine(Repo, "templates")).Select(Path.GetFileName).Order(StringComparer.Ordinal);

        Assert.Equal(["agent", "ci", "dart", "flutter", "next"], folders);
        Assert.Equal(["next", "flutter", "dart"], ProjectTemplates.Names);
    }

    [Theory]
    [MemberData(nameof(Templates))]
    public void A_template_follows_the_layout_rules(string name)
    {
        var template = ProjectTemplates.Get(name);
        var targets = template.Files.Select(f => f.Target).ToList();

        Assert.False(string.IsNullOrWhiteSpace(template.Description));
        Assert.Contains(template.Sdk, (string[])["orvano", "orvano_flutter"]);
        Assert.NotEmpty(template.NextSteps);
        Assert.Contains("README.md", targets);
        Assert.Contains(".gitignore", targets);
        Assert.InRange(template.Files.Count, 1, 64);
        Assert.All(template.Files, f => Assert.InRange(f.Bytes.Length, 1, 512 * 1024));

        var rules = new SourcePaths(10_000);
        foreach (var file in template.Files)
        {
            var segments = file.Target.Split('/');
            Assert.DoesNotContain(segments[0], Forbidden);
            Assert.DoesNotContain(segments[^1], Lockfiles);
            Assert.All(file.Source.Split('/'), s => Assert.False(s.StartsWith('.'), $"{file.Source}: name a dot file dot_<name>."));
            foreach (var segment in segments)
            {
                Assert.False(segment.EndsWith('.') || segment.EndsWith(' '), $"{file.Target} ends a name with a dot or a space.");
                Assert.DoesNotContain(segment.Split('.')[0].ToUpperInvariant(), WindowsReserved);
            }

            rules.CountEntry();
            rules.AddFile(file.Target);
        }

        Assert.Equal(targets.Count, targets.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Theory]
    [MemberData(nameof(Templates))]
    public void Placeholders_are_known_and_only_in_tmpl_files(string name)
    {
        foreach (var file in ProjectTemplates.Get(name).Files)
        {
            var text = Encoding.UTF8.GetString(file.Bytes);
            var found = Placeholder().Matches(text).Select(m => m.Groups[1].Value).ToList();
            if (file.IsTemplate)
            {
                Assert.All(found, p => Assert.Contains(p, ProjectTemplates.Placeholders));
            }
            else
            {
                Assert.Empty(found);
            }
        }
    }

    [Theory]
    [InlineData("next", "package.json.tmpl", "\"orvano\": \"^{{sdk_version}}\"")]
    [InlineData("flutter", "pubspec.yaml.tmpl", "orvano_flutter: ^{{sdk_version}}")]
    [InlineData("dart", "pubspec.yaml.tmpl", "orvano: ^{{sdk_version}}")]
    public void The_sdk_dependency_is_the_cli_version(string name, string source, string line)
    {
        var file = ProjectTemplates.Get(name).Files.Single(f => f.Source == source);

        Assert.Contains(line, Encoding.UTF8.GetString(file.Bytes), StringComparison.Ordinal);
    }

    [Fact]
    public void No_template_holds_a_token_or_an_unignored_env_file()
    {
        foreach (var folder in Folders)
        {
            foreach (var file in ProjectTemplates.Files(folder))
            {
                Assert.DoesNotMatch(TokenShape(), Encoding.UTF8.GetString(file.Bytes));
            }
        }

        foreach (var name in ProjectTemplates.Names)
        {
            var template = ProjectTemplates.Get(name);
            var ignore = Encoding.UTF8.GetString(template.Files.Single(f => f.Target == ".gitignore").Bytes).Split('\n')
                .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
            foreach (var env in template.Files.Select(f => f.Target).Where(t => Path.GetFileName(t).StartsWith(".env", StringComparison.Ordinal)))
            {
                Assert.Contains(ignore, line => Regex.IsMatch(env, "^" + Regex.Escape(line).Replace("\\*", "[^/]*", StringComparison.Ordinal) + "$"));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Templates))]
    public void Each_template_has_a_stack_part_for_agents_md(string name)
    {
        var block = ProjectTemplates.AgentsBlock(name);

        Assert.StartsWith("## Orvano\n", block, StringComparison.Ordinal);
        Assert.Contains("\n### Stack\n", block, StringComparison.Ordinal);
        Assert.EndsWith("\n", block, StringComparison.Ordinal);
        Assert.DoesNotContain("prj_", block, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", block, StringComparison.Ordinal);
        Assert.DoesNotContain("<!-- orvano:", block, StringComparison.Ordinal);
    }

    private static readonly TemplateValues Values =
        new("https://orvano.example.com", "prj_01jf0000000000000000000000", "My *app*", "my-app", "my_app", "1.2.3", "next");

    [Fact]
    public void Placeholders_fill_in_one_pass()
    {
        var values = Values with { ProjectName = "{{project_id}}" };

        Assert.Equal("# {{project\\_id}}", ProjectTemplates.Fill("# {{project_name}}", values, "README.md"));
        Assert.Equal("{{project_id}} prj_01jf0000000000000000000000", ProjectTemplates.Fill("{{project_name}} {{project_id}}", values, "notes.txt"));
    }

    [Fact]
    public void The_project_name_is_escaped_in_markdown()
    {
        Assert.Equal("# My \\*app\\*", ProjectTemplates.Fill("# {{project_name}}", Values, "README.md"));
        Assert.Equal("x \\[a\\](b) \\<c\\> \\# \\| \\` \\_ \\\\", ProjectTemplates.Fill("x {{project_name}}", Values with { ProjectName = "[a](b) <c> # | ` _ \\" }, "AGENTS.md"));
    }

    [Theory]
    [InlineData("a\"b")]
    [InlineData("a'b")]
    [InlineData("a\\b")]
    [InlineData("a$b")]
    [InlineData("a`b")]
    [InlineData("a\nb")]
    public void A_value_that_could_break_out_of_code_is_refused(string name)
    {
        var error = Assert.Throws<CliException>(() => ProjectTemplates.Fill("const n = '{{project_name}}';", Values with { ProjectName = name }, "lib/x.dart"));

        Assert.Equal("cli.input_invalid", error.Code);
    }

    [Fact]
    public void An_unknown_placeholder_is_a_bug()
    {
        Assert.Throws<InvalidOperationException>(() => ProjectTemplates.Fill("{{nope}}", Values, "README.md"));
    }

    [Theory]
    [InlineData("My App", "my-app")]
    [InlineData("..hidden", "hidden")]
    [InlineData("___", "orvano-app")]
    [InlineData("café", "caf")]
    [InlineData("a.b_c-d", "a.b_c-d")]
    public void Npm_names_come_from_the_folder(string folder, string expected) => Assert.Equal(expected, ProjectTemplates.PackageName(folder));

    [Theory]
    [InlineData("My App", "my_app")]
    [InlineData("2048", "app_2048")]
    [InlineData("class", "app_class")]
    [InlineData("my-app.v2", "my_app_v2")]
    [InlineData("---", "orvano_app")]
    public void Dart_names_come_from_the_folder(string folder, string expected) => Assert.Equal(expected, ProjectTemplates.DartPackage(folder));

    [Fact]
    public void Dot_names_and_tmpl_endings_map_to_their_targets()
    {
        Assert.Equal(".env.local", new TemplateFile("dot_env.local.tmpl", []).Target);
        Assert.Equal("app/.well-known/x", new TemplateFile("app/dot_well-known/x", []).Target);
        Assert.Equal("lib/main.dart", new TemplateFile("lib/main.dart", []).Target);
        Assert.False(new TemplateFile("lib/main.dart", []).IsTemplate);
    }

    [Fact]
    public void The_manifest_is_read_and_never_written()
    {
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(Repo, "templates", "next", "template.json")))!;

        Assert.Equal(manifest["description"]!.GetValue<string>(), ProjectTemplates.Get("next").Description);
        Assert.DoesNotContain(ProjectTemplates.Get("next").Files, f => f.Source == ProjectTemplates.ManifestFile);
    }

    [GeneratedRegex(@"\{\{([a-z_]+)\}\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\b(orl|ora|orf|ork)_[A-Za-z0-9]{8,}")]
    private static partial Regex TokenShape();
}
