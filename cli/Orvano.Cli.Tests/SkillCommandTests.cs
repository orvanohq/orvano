using System.CommandLine;
using System.Text.RegularExpressions;
using Orvano.Cli.Commands.Skills;
using Orvano.Cli.Tests.Support;

namespace Orvano.Cli.Tests;

/// <summary>Spec 0078, AC-6 and AC-23: every <c>orvano</c> line a skill shows is a command this CLI has.</summary>
public sealed partial class SkillCommandTests : IDisposable
{
    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    /// <summary>The <c>orvano ...</c> lines of every <c>bash</c> or <c>sh</c> fence, with their skill and line.</summary>
    public static IEnumerable<(string Skill, int Line, string Text)> Lines()
    {
        foreach (var skill in SkillInstaller.BuiltIn.Skills)
        {
            var lines = skill.Markdown.Split('\n');
            string? fence = null;
            for (var i = 0; i < lines.Length; i++)
            {
                if (fence is null)
                {
                    var open = Regex.Match(lines[i], "^```(\\w*)");
                    if (open.Success)
                    {
                        fence = open.Groups[1].Value;
                    }

                    continue;
                }

                if (lines[i].StartsWith("```", StringComparison.Ordinal))
                {
                    fence = null;
                    continue;
                }

                var line = lines[i].StartsWith("$ ", StringComparison.Ordinal) ? lines[i][2..] : lines[i];
                if (fence is "bash" or "sh" && line.StartsWith("orvano ", StringComparison.Ordinal))
                {
                    yield return (skill.Name, i + 1, line);
                }
            }
        }
    }

    /// <summary>A line as tokens (AC-6): cut at <c>|</c>, <c>&amp;&amp;</c>, <c>;</c> or <c> \</c>, placeholders to <c>x</c>, double quotes kept together.</summary>
    public static IReadOnlyList<string> Tokens(string line)
    {
        foreach (var cut in new[] { "|", "&&", ";", " \\" })
        {
            var at = line.IndexOf(cut, StringComparison.Ordinal);
            if (at >= 0)
            {
                line = line[..at];
            }
        }

        line = Placeholder().Replace(line, "x");
        return [.. Token().Matches(line).Select(m => m.Value.Trim('"')).Skip(1)];
    }

    // covers: AC-6
    [Fact]
    public void Every_orvano_line_in_a_skill_parses()
    {
        var root = Cli.Build(_cli.Host(TextWriter.Null, TextWriter.Null));
        var lines = Lines().ToList();
        Assert.True(lines.Count >= 20, $"Only {lines.Count} orvano lines found.");
        var problems = new List<string>();
        foreach (var (skill, number, text) in lines)
        {
            var parse = root.Parse([.. Tokens(text)], new ParserConfiguration { ResponseFileTokenReplacer = null });
            var unknown = parse.Errors.Where(e => e.Message.Contains("Unrecognized", StringComparison.Ordinal)).ToList();
            if (unknown.Count > 0 || parse.CommandResult.Command == root)
            {
                problems.Add($"skills/{skill}/SKILL.md:{number} {text}: {string.Join(" ", unknown.Select(e => e.Message))}");
            }
        }

        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    // covers: AC-6
    [Fact]
    public void The_line_rules_cut_and_replace()
    {
        Assert.Equal(["db", "migrate", "up"], Tokens("orvano db migrate up && npm run build"));
        Assert.Equal(["logs", "--since", "1h"], Tokens("orvano logs --since 1h | head"));
        Assert.Equal(["functions", "deploy", "x", "--dir", "x"], Tokens("orvano functions deploy <name> --dir <folder> \\"));
        Assert.Equal(["link", "--project", "my app"], Tokens("orvano link --project \"my app\"; echo done"));
        Assert.Equal("x", Placeholder().Replace("<a b>", "x"));
    }

    // covers: AC-10, AC-23
    [Fact]
    public void Skills_holds_install_update_and_the_generated_list_and_get()
    {
        var root = Cli.Build(_cli.Host(TextWriter.Null, TextWriter.Null));
        var skills = root.Subcommands.Single(c => c.Name == "skills");
        Assert.Equal(SkillCommands.Description, skills.Description);
        Assert.Equal(["get", "install", "list", "update"], skills.Subcommands.Select(c => c.Name).Order(StringComparer.Ordinal));
    }

    [GeneratedRegex("<[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    [GeneratedRegex("\"[^\"]*\"|\\S+", RegexOptions.CultureInvariant)]
    private static partial Regex Token();
}
