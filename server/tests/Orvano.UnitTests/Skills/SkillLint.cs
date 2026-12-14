using System.Text;
using System.Text.RegularExpressions;
using Orvano.Wire.Skills;

namespace Orvano.UnitTests.Skills;

/// <summary>
/// The skill format rules of spec 0078 (AC-2 to AC-5), as a test helper: every problem names the skill, the line and the fix.
/// <c>sample</c> answers a file's text under <c>website/samples/</c>, or null when it is missing.
/// </summary>
internal static partial class SkillLint
{
    public const string Compatibility =
        "Needs an Orvano server, CLI and SDKs from the same release. An installed copy names that release in metadata.orvano-version.";

    public static readonly string[] Headings = ["## When to use", "## SDK calls", "## Common mistakes", "## Before you finish"];

    public static readonly string[] InlineLanguages = ["bash", "sh", "json", "jsonc", "yaml", "toml", "dotenv", "http", "text", "diff", "xml"];

    private static readonly Dictionary<string, string> ProgramLanguages = new(StringComparer.Ordinal)
    {
        [".ts"] = "ts",
        [".tsx"] = "tsx",
        [".dart"] = "dart",
        [".cs"] = "csharp",
    };

    /// <summary>A span ending in one of these is a file name (<c>orvano.json</c>), not a member chain.</summary>
    private static readonly HashSet<string> FileExtensions = new(StringComparer.Ordinal)
    {
        "json", "jsonc", "yaml", "yml", "toml", "md", "mdx", "ts", "tsx", "js", "mjs", "dart", "cs", "csproj", "html", "css", "txt", "lock", "env", "plist", "xml",
    };

    private static readonly HashSet<string> RefusedSamples = new(StringComparer.Ordinal)
    {
        "typescript/orvano-types.ts",
        "dart/orvano_types.dart",
        "csharp/OrvanoTypes.cs",
        "csharp/Program.cs",
    };

    public static IReadOnlyList<string> Check(string folder, string text, Func<string, string?> sample)
    {
        var problems = new List<string>();
        void Report(int line, string message) => problems.Add($"skills/{folder}/SKILL.md:{line} {message}");

        if (text.Length > 0 && text[0] == '﻿')
        {
            Report(1, "starts with a byte order mark. Save it as UTF-8 without one.");
        }

        if (text.Contains('\r', StringComparison.Ordinal))
        {
            Report(1, "has \\r line endings. Use \\n only.");
        }

        if (!text.EndsWith('\n') || text.EndsWith("\n\n", StringComparison.Ordinal))
        {
            Report(1, "must end with exactly one newline.");
        }

        if (Encoding.UTF8.GetByteCount(text) > 32 * 1024)
        {
            Report(1, "is over 32 KiB. Shorten it.");
        }

        var lines = SkillPack.Normalize(text).TrimEnd('\n').Split('\n');
        if (lines.Length > 500)
        {
            Report(501, "is over 500 lines. Shorten it.");
        }

        var front = SkillFrontMatter.Parse(SkillPack.Normalize(text));
        if (front is null)
        {
            Report(1, "has no front matter. Open the file with a --- line, the keys, and a closing --- line.");
            return problems;
        }

        CheckFrontMatter(folder, front, Report);
        var body = front.EndLine + 1;

        // Fences, markers and the lines outside fences.
        var outside = new bool[lines.Length];
        var shownSamples = new List<string>();
        string? fence = null;
        for (var i = body; i < lines.Length; i++)
        {
            var line = lines[i];
            if (fence is not null)
            {
                var close = FenceClose().Match(line);
                if (close.Success && close.Groups[1].Value[0] == fence[0] && close.Groups[1].Value.Length >= fence.Length)
                {
                    fence = null;
                }

                continue;
            }

            var open = FenceOpen().Match(line);
            if (!open.Success)
            {
                outside[i] = true;
                var markerOnly = Marker().Match(line);
                if (markerOnly.Success && (i + 1 >= lines.Length || !FenceOpen().IsMatch(lines[i + 1])))
                {
                    Report(i + 1, $"has a sample marker not followed by a code block. Put the block of website/samples/{markerOnly.Groups[1].Value} on the next line.");
                }

                continue;
            }

            fence = open.Groups[1].Value;
            var language = open.Groups[2].Value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            var marker = i > 0 ? Marker().Match(lines[i - 1]) : Match.Empty;
            if (language.Length == 0)
            {
                Report(i + 1, $"has a code block with no language. Name one of {string.Join(", ", InlineLanguages)}, or show a sample.");
            }
            else if (ProgramLanguages.ContainsValue(language))
            {
                if (!marker.Success)
                {
                    Report(i + 1, $"has a {language} block with no sample marker. Put <!-- sample: <path> --> above it and copy that file from website/samples/ into the block.");
                }
                else
                {
                    var path = marker.Groups[1].Value;
                    var expected = SampleText(path, language, sample, out var refusal);
                    if (refusal is not null)
                    {
                        Report(i, refusal);
                    }
                    else
                    {
                        var end = i + 1;
                        while (end < lines.Length && !(FenceClose().Match(lines[end]) is { Success: true } c && c.Groups[1].Value[0] == fence[0] && c.Groups[1].Value.Length >= fence.Length))
                        {
                            end++;
                        }

                        var block = string.Join('\n', lines[(i + 1)..Math.Min(end, lines.Length)]);
                        if (block != expected)
                        {
                            Report(i + 1, $"has a block that differs from website/samples/{path}. Copy website/samples/{path} into the block.");
                        }

                        shownSamples.Add(expected!);
                    }
                }
            }
            else if (!InlineLanguages.Contains(language, StringComparer.Ordinal))
            {
                Report(i + 1, $"has a code block in \"{language}\", which is not on the inline list ({string.Join(", ", InlineLanguages)}). Show program code from a sample.");
            }
            else if (marker.Success)
            {
                Report(i, $"has a sample marker above a {language} block. Markers go only above ts, tsx, dart or csharp blocks.");
            }
        }

        if (fence is not null)
        {
            Report(lines.Length, "has a code block that never closes. Close it with a ``` line.");
        }

        CheckHeadings(lines, outside, body, Report);
        CheckSpans(lines, outside, shownSamples, Report);
        return problems;
    }

    private static void CheckFrontMatter(string folder, SkillFrontMatter front, Action<int, string> report)
    {
        string[] keys = ["name", "description", "license", "compatibility"];
        if (front.Lines.Count != keys.Length || !front.Keys.SequenceEqual(keys))
        {
            report(2, "front matter must hold exactly name, description, license and compatibility, in that order, one line each.");
        }

        var name = front.Get("name");
        if (name != folder || !SkillNames.IsValid(name))
        {
            report(2, $"name must equal the folder name ({folder}) and match {SkillNames.Pattern}.");
        }

        var description = front.Get("description") ?? "";
        if (description.Length is 0 or > 1024 || !description.StartsWith("Use when ", StringComparison.Ordinal)
            || description.Contains(": ", StringComparison.Ordinal) || description.Contains(" #", StringComparison.Ordinal)
            || description.Contains('"', StringComparison.Ordinal) || description.Contains('`', StringComparison.Ordinal))
        {
            report(3, "description must be one plain line of 1 to 1,024 characters that starts with \"Use when\", with no quotes, backticks, \": \" or \" #\".");
        }

        if (front.Get("license") != "MIT")
        {
            report(4, "license must be MIT.");
        }

        if (front.Get("compatibility") != Compatibility)
        {
            report(5, $"compatibility must be: {Compatibility}");
        }
    }

    private static void CheckHeadings(string[] lines, bool[] outside, int body, Action<int, string> report)
    {
        var headings = new List<(int Line, string Text)>();
        for (var i = body; i < lines.Length; i++)
        {
            if (outside[i] && lines[i].StartsWith("## ", StringComparison.Ordinal))
            {
                headings.Add((i, lines[i].TrimEnd()));
            }
        }

        var next = 0;
        foreach (var (_, text) in headings)
        {
            if (next < Headings.Length && text == Headings[next])
            {
                next++;
            }
        }

        if (next < Headings.Length)
        {
            report(body + 1, $"needs the headings {string.Join(", ", Headings)} in that order; {Headings[next]} is missing or out of order.");
            return;
        }

        var start = headings.Last(h => h.Text == Headings[^1]).Line;
        var items = 0;
        for (var i = start + 1; i < lines.Length; i++)
        {
            if (outside[i] && lines[i].StartsWith("## ", StringComparison.Ordinal))
            {
                break;
            }

            if (lines[i].Length == 0)
            {
                continue;
            }

            if (lines[i].StartsWith("- [ ] ", StringComparison.Ordinal) && lines[i].Length > 6)
            {
                items++;
            }
            else
            {
                report(i + 1, "is in ## Before you finish, which holds only - [ ] items and blank lines.");
            }
        }

        if (items < 3)
        {
            report(start + 1, "## Before you finish needs at least three - [ ] items.");
        }
    }

    private static void CheckSpans(string[] lines, bool[] outside, List<string> samples, Action<int, string> report)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            if (!outside[i])
            {
                continue;
            }

            foreach (Match span in Span().Matches(lines[i]))
            {
                var code = span.Groups[2].Value.Trim();
                if (code.Contains('(', StringComparison.Ordinal))
                {
                    report(i + 1, $"has the inline code `{code}` with a parenthesis. Show calls only from a sample block.");
                    continue;
                }

                if (!MemberChain().IsMatch(code) || FileExtensions.Contains(code[(code.LastIndexOf('.') + 1)..]))
                {
                    continue;
                }

                var first = code[..code.IndexOf('.', StringComparison.Ordinal)];
                var word = new Regex($@"\b{Regex.Escape(first)}\b", RegexOptions.CultureInvariant);
                if (samples.Any(word.IsMatch) && !samples.Any(s => s.Contains(code, StringComparison.Ordinal)))
                {
                    report(i + 1, $"names `{code}`, which no sample this skill shows contains. Name a member the sample shows, or show a sample that has it.");
                }
            }
        }
    }

    private static string? SampleText(string path, string language, Func<string, string?> sample, out string? refusal)
    {
        refusal = null;
        var extension = Path.GetExtension(path);
        if (path.StartsWith("cli/", StringComparison.Ordinal) || RefusedSamples.Contains(path) || path.Contains("..", StringComparison.Ordinal))
        {
            refusal = $"names website/samples/{path}, which a skill may not show. Pick a sample a docs page shows.";
            return null;
        }

        if (!ProgramLanguages.TryGetValue(extension, out var expected) || expected != language)
        {
            refusal = $"names website/samples/{path} above a {language} block. The extension gives the language: .ts ts, .tsx tsx, .dart dart, .cs csharp.";
            return null;
        }

        var text = sample(path);
        if (text is null)
        {
            refusal = $"names website/samples/{path}, which does not exist. Pick a file under website/samples/.";
            return null;
        }

        var normalized = SkillPack.Normalize(text);
        return normalized.EndsWith('\n') ? normalized[..^1] : normalized;
    }

    [GeneratedRegex(@"^(`{3,}|~{3,})(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex FenceOpen();

    [GeneratedRegex(@"^(`{3,}|~{3,})\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex FenceClose();

    [GeneratedRegex(@"^<!-- sample: (\S+) -->$", RegexOptions.CultureInvariant)]
    private static partial Regex Marker();

    [GeneratedRegex(@"(`+)(.+?)\1", RegexOptions.CultureInvariant)]
    private static partial Regex Span();

    [GeneratedRegex(@"^[a-z][A-Za-z0-9]*(\.[a-z][A-Za-z0-9]*)+$", RegexOptions.CultureInvariant)]
    private static partial Regex MemberChain();
}
