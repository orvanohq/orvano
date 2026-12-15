using System.Text;
using System.Text.RegularExpressions;
using Orvano.Cli.Tests.Support;

namespace Orvano.Cli.Tests;

/// <summary>
/// Spec 0085, AC-12 and AC-13: every <c>orvano</c> command written in a <c>bash</c> or <c>sh</c> block of a docs page parses
/// with the real command tree, so the docs cannot show a command or flag the CLI does not have.
/// </summary>
public sealed class DocsCommandLineTests : IDisposable
{
    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    private static string RepoRoot()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Orvano.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No repo root above the test folder.");
        }

        return root;
    }

    // covers: AC-12
    [Fact]
    public void Every_orvano_command_in_the_docs_parses()
    {
        var pages = Path.Combine(RepoRoot(), "website", "src", "content", "docs");
        var files = Directory.GetFiles(pages, "*.md*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".md", StringComparison.Ordinal) || f.EndsWith(".mdx", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(files);

        using var output = new StringWriter();
        var root = Cli.Build(_cli.Host(output, output));
        var found = 0;
        var failures = new StringBuilder();
        foreach (var file in files)
        {
            foreach (var command in DocsCommands.Extract(File.ReadAllText(file)))
            {
                found++;
                var errors = root.Parse(command.Args.ToArray(), new System.CommandLine.ParserConfiguration { ResponseFileTokenReplacer = null }).Errors;
                if (errors.Count > 0)
                {
                    failures.Append(Path.GetRelativePath(pages, file)).Append(':').Append(command.Line).Append(' ')
                        .Append(command.Text).Append(" => ").AppendJoin("; ", errors.Select(e => e.Message)).Append('\n');
                }
            }
        }

        Assert.True(failures.Length == 0, "Commands in the docs that the CLI does not parse:\n" + failures);
        Assert.True(found >= 100, $"Only {found} orvano commands found in the docs; the extractor is likely broken.");
    }

    // covers: AC-12
    [Fact]
    public void A_misspelled_command_does_not_parse()
    {
        using var output = new StringWriter();
        var root = Cli.Build(_cli.Host(output, output));
        var args = DocsCommands.Extract("```bash\norvano storage bukets list\n```\n").Single().Args.ToArray();
        Assert.NotEmpty(root.Parse(args, new System.CommandLine.ParserConfiguration { ResponseFileTokenReplacer = null }).Errors);
    }

    // covers: AC-13
    [Theory]
    [InlineData("orvano projects list", "projects|list")]
    [InlineData("$ orvano whoami", "whoami")]
    [InlineData("orvano storage cp ./a.png \\\n  documents/a.png", "storage|cp|./a.png|documents/a.png")]
    [InlineData("orvano login && orvano link prj_1", "login;link|prj_1")]
    [InlineData("orvano logs --json | jq '.level'", "logs|--json")]
    [InlineData("export ID=$(orvano projects create --name a --json | jq -r .id)", "projects|create|--name|a|--json")]
    [InlineData("orvano db migrate apply # then check", "db|migrate|apply")]
    [InlineData("orvano projects create --name \"My app\"", "projects|create|--name|My app")]
    [InlineData("orvano keys get <api_key_id>", "keys|get|x")]
    [InlineData("orvano keys get $KEY_ID", "keys|get|x")]
    [InlineData("orvano storage cp --data=$FILE a b", "storage|cp|--data=x|a|b")]
    [InlineData("orvano functions get …", "functions|get|x")]
    [InlineData("orvano functions get ...", "functions|get|x")]
    [InlineData("orvano webhooks update hook --send ''", "webhooks|update|hook|--send|")]
    [InlineData("orvano db rows insert posts --data @row.json", "db|rows|insert|posts|--data|@row.json")]
    [InlineData("orvano logs > out.txt 2>&1", "logs")]
    [InlineData("ORVANO_URL=https://orvano.example.com orvano whoami", "whoami")]
    [InlineData("sudo orvano server init --dry-run", "server|init|--dry-run")]
    [InlineData("npx orvano whoami", "")]
    [InlineData("claude mcp add orvano -- orvano mcp", "")]
    [InlineData("echo 'orvano whoami'", "")]
    [InlineData("# orvano whoami", "")]
    public void The_extractor_finds_the_commands_a_shell_would_run(string line, string expected)
    {
        var page = $"Text.\n\n```bash\n{line}\n```\n\n```json\n{{\"orvano\": 1}}\n```\n";
        var got = DocsCommands.Extract(page).Select(c => string.Join('|', c.Args));
        Assert.Equal(expected, string.Join(';', got));
    }

    // covers: AC-13
    [Fact]
    public void A_fence_indented_in_a_list_item_counts()
    {
        const string Page = "1. Sign in:\n\n   ```bash\n   orvano login\n   ```\n";
        var got = DocsCommands.Extract(Page).Single();
        Assert.Equal(4, got.Line);
        Assert.Equal(["login"], got.Args);
    }

    // covers: AC-13
    [Fact]
    public void A_heredoc_body_is_skipped()
    {
        const string Page = "```bash\ncat > orvano.json <<'EOF'\norvano nope --at-all\nEOF\norvano whoami\n"
            + "cat <<-END\n\torvano nope\n\tEND\norvano db rows insert posts --data - <<EOF\n{\"title\": \"orvano x\"}\nEOF\n```\n";
        var got = DocsCommands.Extract(Page).Select(c => (c.Line, string.Join('|', c.Args))).ToList();
        Assert.Equal([(5, "whoami"), (9, "db|rows|insert|posts|--data|-")], got);
    }

    // covers: AC-13
    [Fact]
    public void Only_bash_and_sh_blocks_count_and_lines_are_reported_from_one()
    {
        const string Page = "```text\norvano nope\n```\n\n````sh\norvano whoami\n```\nstill inside\n````\n\n```bash\n\norvano projects list\n```\n";
        var got = DocsCommands.Extract(Page).ToList();
        Assert.Equal([6, 13], got.Select(c => c.Line));
    }
}

/// <summary>Finds the <c>orvano</c> commands in a page's <c>bash</c> and <c>sh</c> blocks (spec 0085, *Command extraction*).</summary>
internal static partial class DocsCommands
{
    /// <summary>One command: the page line it starts on (from 1), its text and the arguments after <c>orvano</c>.</summary>
    public sealed record Found(int Line, string Text, IReadOnlyList<string> Args);

    [GeneratedRegex(@"^ {0,3}(`{3,}|~{3,})(.*)$")]
    private static partial Regex FenceOpen();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*=")]
    private static partial Regex Assignment();

    [GeneratedRegex(@"^(\d?>>?|<|&>|\d?>&\d)")]
    private static partial Regex Redirection();

    [GeneratedRegex(@"^<[^<>\s]+>$")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"<<(?!<)(-?)\s*['""]?([A-Za-z_][A-Za-z0-9_]*)['""]?")]
    private static partial Regex Heredoc();

    public static IEnumerable<Found> Extract(string page)
    {
        ArgumentNullException.ThrowIfNull(page);
        var lines = page.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string? fence = null;
        string? heredoc = null;
        var heredocTabs = false;
        var shell = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (fence is not null)
            {
                var trimmed = line.TrimStart(' ');
                if (line.Length - trimmed.Length <= 3 && trimmed.TrimEnd().Length >= fence.Length
                    && trimmed.TrimEnd().All(c => c == fence[0]) && trimmed.StartsWith(fence, StringComparison.Ordinal))
                {
                    fence = null;
                    heredoc = null;
                    continue;
                }

                if (!shell)
                {
                    continue;
                }

                // A heredoc body is input to a command, not a command: skip it up to its terminator line.
                if (heredoc is not null)
                {
                    if ((heredocTabs ? line.TrimStart('\t') : line).Trim() == heredoc)
                    {
                        heredoc = null;
                    }

                    continue;
                }

                var start = i;
                var logical = new StringBuilder(line);
                while (logical.Length > 0 && logical[^1] == '\\' && i + 1 < lines.Length)
                {
                    logical.Length--;
                    logical.Append(' ').Append(lines[++i]);
                }

                var text = logical.ToString().Trim();
                if (text.StartsWith("$ ", StringComparison.Ordinal))
                {
                    text = text[2..];
                }

                var opens = Heredoc().Match(text);
                if (opens.Success)
                {
                    heredoc = opens.Groups[2].Value;
                    heredocTabs = opens.Groups[1].Value == "-";
                }

                foreach (var command in Commands(text))
                {
                    var words = command;
                    var first = words.FindIndex(w => !Assignment().IsMatch(w));
                    // sudo orvano server init (spec 0089) is an orvano command too.
                    if (first >= 0 && first + 1 < words.Count && words[first] == "sudo")
                    {
                        first++;
                    }

                    if (first < 0 || words[first] != "orvano")
                    {
                        continue;
                    }

                    var args = new List<string>();
                    foreach (var word in words.Skip(first + 1))
                    {
                        if (Redirection().IsMatch(word) && !Placeholder().IsMatch(word))
                        {
                            break;
                        }

                        args.Add(Value(word));
                    }

                    yield return new Found(start + 1, text, args);
                }

                continue;
            }

            var open = FenceOpen().Match(line);
            if (open.Success)
            {
                fence = open.Groups[1].Value;
                var lang = open.Groups[2].Value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                shell = lang is "bash" or "sh";
            }
        }
    }

    // A placeholder (<name>, … or ...) or a word that holds a variable stands for a value; a flag keeps its name.
    private static string Value(string word)
    {
        if (Placeholder().IsMatch(word) || word is "…" or "...")
        {
            return "x";
        }

        if (!word.Contains('$', StringComparison.Ordinal))
        {
            return word;
        }

        var equals = word.IndexOf('=', StringComparison.Ordinal);
        return word.StartsWith("--", StringComparison.Ordinal) && equals > 0 ? word[..(equals + 1)] + "x" : "x";
    }

    // Splits one logical line into commands (each a list of words) the shell way: quotes, escapes, comments,
    // the operators &&, ||, ;, | and &, and the inside of $( ... ) as a command of its own.
    private static List<List<string>> Commands(string text)
    {
        var commands = new List<List<string>>();
        var words = new List<string>();
        var word = new StringBuilder();
        var inWord = false;

        void EndWord()
        {
            if (inWord)
            {
                words.Add(word.ToString());
                word.Clear();
                inWord = false;
            }
        }

        void EndCommand()
        {
            EndWord();
            if (words.Count > 0)
            {
                commands.Add(words);
                words = [];
            }
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\'')
            {
                var close = text.IndexOf('\'', i + 1);
                close = close < 0 ? text.Length : close;
                word.Append(text, i + 1, close - i - 1);
                inWord = true;
                i = close;
            }
            else if (c == '"')
            {
                inWord = true;
                for (i++; i < text.Length && text[i] != '"'; i++)
                {
                    if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '\\' or '$' or '`')
                    {
                        i++;
                    }

                    word.Append(text[i]);
                }
            }
            else if (c == '\\' && i + 1 < text.Length)
            {
                word.Append(text[++i]);
                inWord = true;
            }
            else if (c == '$' && i + 1 < text.Length && text[i + 1] == '(')
            {
                var depth = 0;
                var j = i + 1;
                for (; j < text.Length; j++)
                {
                    if (text[j] == '(')
                    {
                        depth++;
                    }
                    else if (text[j] == ')' && --depth == 0)
                    {
                        break;
                    }
                }

                commands.AddRange(Commands(text[(i + 2)..Math.Min(j, text.Length)]));
                word.Append('$');
                inWord = true;
                i = j;
            }
            else if (c == '#' && !inWord)
            {
                break;
            }
            else if (char.IsWhiteSpace(c))
            {
                EndWord();
            }
            else if (c is ';' or '|' or '&' && !(c == '&' && inWord && word.Length > 0 && word[^1] == '>'))
            {
                if (c == '&' && i + 1 < text.Length && text[i + 1] == '>')
                {
                    word.Append(c);
                    inWord = true;
                    continue;
                }

                EndCommand();
                if (i + 1 < text.Length && text[i + 1] == c)
                {
                    i++;
                }
            }
            else
            {
                word.Append(c);
                inWord = true;
            }
        }

        EndCommand();
        return commands;
    }
}
