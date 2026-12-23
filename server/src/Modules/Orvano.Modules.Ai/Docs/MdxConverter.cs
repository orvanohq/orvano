using System.Text;
using System.Text.RegularExpressions;

namespace Orvano.Modules.Ai.Docs;

/// <summary>One section of a docs page: the part before the first heading, or a <c>##</c> or <c>###</c> heading and its text.</summary>
/// <param name="Heading">The heading text without Markdown marks, or null for the part before the first heading.</param>
/// <param name="Anchor">The heading's anchor as the docs site makes it, or null.</param>
/// <param name="Text">The section's Markdown, the heading line included.</param>
internal sealed record DocSection(string? Heading, string? Anchor, string Text);

/// <summary>A docs page turned into Markdown (spec 0069, "Docs conversion").</summary>
/// <param name="Slug">The page's slug, such as <c>start/mcp</c>.</param>
/// <param name="Title">The front matter title.</param>
/// <param name="Description">The front matter description, or empty.</param>
/// <param name="Markdown">The whole page as Markdown, opening with <c># title</c>.</param>
/// <param name="Sections">The page cut at its <c>##</c> and <c>###</c> headings, for search.</param>
/// <param name="Problems">What the converter could not handle; empty for a good page. The docs pack test fails on any.</param>
internal sealed record DocPageContent(string Slug, string Title, string Description, string Markdown, IReadOnlyList<DocSection> Sections, IReadOnlyList<string> Problems);

/// <summary>
/// Turns one website <c>.mdx</c> page into plain Markdown (spec 0069, AC-8): front matter read and removed, imports and
/// JSX comments removed, <c>&lt;Sample&gt;</c>, <c>&lt;Starter&gt;</c> and <c>&lt;ErrorList /&gt;</c> replaced, docs links
/// rewritten to <c>orvano://docs/</c> URIs, code fences left byte for byte. Line based and pure.
/// </summary>
internal static partial class MdxConverter
{
    /// <summary>The URI prefix of a docs page.</summary>
    public const string UriPrefix = "orvano://docs/";

    /// <summary>The text that takes the place of <c>&lt;ErrorList /&gt;</c>.</summary>
    public const string ErrorListText = "The full list of error codes, with their status, meaning and hint, is served at GET /v1/contract/errors.";

    // The language a code block gets, by file extension: the union of Sample.astro's and Starter.astro's maps.
    private static readonly Dictionary<string, string> Languages = new(StringComparer.Ordinal)
    {
        [".ts"] = "ts",
        [".tsx"] = "tsx",
        [".dart"] = "dart",
        [".json"] = "json",
        [".js"] = "js",
        [".yaml"] = "yaml",
        [".cs"] = "csharp",
        [".csproj"] = "xml",
    };

    /// <summary>The slug of the page at <paramref name="path"/>, relative to the docs folder (<c>start/mcp.mdx</c>).</summary>
    public static string SlugOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var slug = path.Replace('\\', '/');
        if (slug.EndsWith(".mdx", StringComparison.Ordinal))
        {
            slug = slug[..^4];
        }

        if (slug == "index")
        {
            return "index";
        }

        return slug.EndsWith("/index", StringComparison.Ordinal) ? slug[..^6] : slug;
    }

    /// <summary>
    /// Converts one page. <paramref name="sample"/> answers a file under <c>website/samples/</c> by its path, and
    /// <paramref name="starter"/> a file under <c>runtimes/</c> by <c>&lt;runtime&gt;/template/&lt;file&gt;</c>; each null when missing.
    /// <paramref name="publicUrl"/> answers the docs site address of a slug the pack does not hold (a generated page, spec
    /// 0099), and null for one it does; with none given, every link stays in the pack.
    /// </summary>
    public static DocPageContent Convert(string path, string text, Func<string, string?> sample, Func<string, string?> starter,
        Func<string, string?>? publicUrl = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(starter);
        var slug = SlugOf(path);
        var problems = new List<string>();
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var (title, description, bodyStart) = ReadFrontMatter(lines, problems);

        var output = new StringBuilder();
        output.Append("# ").Append(title).Append("\n\n");
        if (description.Length > 0)
        {
            output.Append(description).Append("\n\n");
        }

        string? fence = null;
        var inComment = false;
        var inAside = false;
        var blankRun = 1; // The header above ends in a blank line.
        for (var i = bodyStart; i < lines.Length; i++)
        {
            var line = lines[i];
            if (fence is not null)
            {
                Write(output, line, ref blankRun);
                if (ClosesFence(line, fence))
                {
                    fence = null;
                }

                continue;
            }

            if (OpensFence(line) is { } opened)
            {
                fence = opened;
                Write(output, line, ref blankRun);
                continue;
            }

            if (inComment)
            {
                var end = line.IndexOf("*/}", StringComparison.Ordinal);
                if (end < 0)
                {
                    continue;
                }

                inComment = false;
                line = line[(end + 3)..];
                if (line.Trim().Length == 0)
                {
                    continue;
                }
            }

            if (ImportLine().IsMatch(line))
            {
                continue;
            }

            line = OneLineComment().Replace(line, "");
            var open = line.IndexOf("{/*", StringComparison.Ordinal);
            if (open >= 0)
            {
                inComment = true;
                line = line[..open];
                if (line.Trim().Length == 0)
                {
                    continue;
                }
            }

            var trimmed = line.Trim();
            if (AsideOpen().Match(trimmed) is { Success: true } aside)
            {
                if (inAside)
                {
                    problems.Add($"{slug}: an aside opens inside another aside.");
                }

                inAside = true;
                var label = aside.Groups["title"].Success ? aside.Groups["title"].Value : AsideLabel(aside.Groups["kind"].Value);
                Write(output, $"> **{label}:**", ref blankRun);
                continue;
            }

            if (trimmed == ":::" && inAside)
            {
                inAside = false;
                Write(output, "", ref blankRun);
                continue;
            }

            if (SampleTag().Match(trimmed) is { Success: true } sampleMatch)
            {
                var file = sampleMatch.Groups["file"].Value;
                var code = sample(file);
                if (code is null)
                {
                    problems.Add($"{slug}: the sample {file} is missing.");
                    continue;
                }

                var name = sampleMatch.Groups["title"].Success ? sampleMatch.Groups["title"].Value : file.Split('/')[^1];
                WriteCode(output, name, file, code, problems, slug, ref blankRun);
                continue;
            }

            if (StarterTag().Match(trimmed) is { Success: true } starterMatch)
            {
                var runtime = starterMatch.Groups["runtime"].Value;
                var file = starterMatch.Groups["file"].Value;
                var code = starter($"{runtime}/template/{file}");
                if (code is null)
                {
                    problems.Add($"{slug}: the starter file {runtime}/{file} is missing.");
                    continue;
                }

                WriteCode(output, $"{runtime}/{file}", file, code, problems, slug, ref blankRun);
                continue;
            }

            if (ErrorListTag().IsMatch(trimmed))
            {
                Write(output, ErrorListText, ref blankRun);
                continue;
            }

            if (ComponentTag().Match(WithoutInlineCode(line)) is { Success: true } component)
            {
                problems.Add($"{slug}: the component {component.Groups["name"].Value} has no Markdown form.");
            }

            var rewritten = RewriteLinks(line, slug, publicUrl);
            Write(output, inAside ? (rewritten.Length == 0 ? ">" : "> " + rewritten) : rewritten, ref blankRun);
        }

        if (fence is not null)
        {
            problems.Add($"{slug}: a code fence is never closed.");
        }

        if (inComment)
        {
            problems.Add($"{slug}: a JSX comment is never closed.");
        }

        if (inAside)
        {
            problems.Add($"{slug}: an aside is never closed.");
        }

        var markdown = output.ToString().TrimEnd() + "\n";
        return new DocPageContent(slug, title, description, markdown, Sections(markdown), problems);
    }

    /// <summary>The anchor the docs site gives a heading: lowercase, spaces to <c>-</c>, other marks dropped, repeats numbered.</summary>
    public static string AnchorOf(string heading, Dictionary<string, int> seen)
    {
        ArgumentNullException.ThrowIfNull(heading);
        ArgumentNullException.ThrowIfNull(seen);
        var slug = new StringBuilder();
        foreach (var c in heading.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_')
            {
                slug.Append(c);
            }
            else if (c == ' ')
            {
                slug.Append('-');
            }
        }

        var anchor = slug.ToString();
        if (seen.TryGetValue(anchor, out var count))
        {
            seen[anchor] = count + 1;
            return $"{anchor}-{count}";
        }

        seen[anchor] = 1;
        return anchor;
    }

    /// <summary>A heading's text with its inline Markdown marks removed: code ticks, emphasis and link targets.</summary>
    public static string PlainHeading(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var plain = MarkdownLink().Replace(text, "${text}");
        return plain.Replace("`", "", StringComparison.Ordinal).Replace("**", "", StringComparison.Ordinal).Trim();
    }

    private static (string Title, string Description, int BodyStart) ReadFrontMatter(string[] lines, List<string> problems)
    {
        string? title = null;
        var description = "";
        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            problems.Add("The page has no front matter.");
            return ("", "", 0);
        }

        var end = 1;
        for (; end < lines.Length && lines[end].Trim() != "---"; end++)
        {
            var line = lines[end];
            // Only top level keys count; nested ones (sidebar:) start with a space.
            if (line.StartsWith("title:", StringComparison.Ordinal))
            {
                title = Scalar(line["title:".Length..], "title", problems);
            }
            else if (line.StartsWith("description:", StringComparison.Ordinal))
            {
                description = Scalar(line["description:".Length..], "description", problems);
            }
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            problems.Add("The page's front matter has no title.");
            title = "";
        }

        return (title, description, Math.Min(end + 1, lines.Length));
    }

    // A plain YAML scalar: trimmed, and unquoted when quoted (the docs use no escapes in titles). A block scalar is a problem.
    private static string Scalar(string value, string key, List<string> problems)
    {
        var text = value.Trim();
        if (text.Length > 0 && text[0] is '|' or '>')
        {
            problems.Add($"The front matter {key} is a block scalar; write it on one line.");
            return "";
        }

        if (text.Length >= 2 && ((text[0] == '"' && text[^1] == '"') || (text[0] == '\'' && text[^1] == '\'')))
        {
            text = text[1..^1];
        }

        return text;
    }

    private static string? OpensFence(string line)
    {
        var match = FenceMarker().Match(line);
        return match.Success ? match.Groups["marker"].Value : null;
    }

    private static bool ClosesFence(string line, string fence)
    {
        var trimmed = line.Trim();
        return trimmed.Length >= fence.Length && trimmed.All(c => c == fence[0]);
    }

    private static void WriteCode(StringBuilder output, string name, string file, string code, List<string> problems, string slug, ref int blankRun)
    {
        var dot = file.LastIndexOf('.');
        var language = dot >= 0 && Languages.TryGetValue(file[dot..], out var known) ? known : null;
        if (language is null)
        {
            problems.Add($"{slug}: {file} has no known language.");
            language = "";
        }

        var body = code.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');
        var marker = body.Contains("```", StringComparison.Ordinal) ? "````" : "```";
        Write(output, $"`{name}`", ref blankRun);
        Write(output, "", ref blankRun);
        Write(output, marker + language, ref blankRun);
        foreach (var codeLine in body.Split('\n'))
        {
            Write(output, codeLine, ref blankRun, keepBlanks: true);
        }

        Write(output, marker, ref blankRun);
    }

    // Writes one line, folding runs of blank lines into one (outside code) so removed lines leave no gaps.
    private static void Write(StringBuilder output, string line, ref int blankRun, bool keepBlanks = false)
    {
        if (line.Trim().Length == 0 && !keepBlanks)
        {
            blankRun++;
            if (blankRun > 1)
            {
                return;
            }
        }
        else
        {
            blankRun = 0;
        }

        output.Append(line).Append('\n');
    }

    // Rewrites docs links outside inline code: /docs/<path>/ to orvano://docs/<slug>, or to the docs site when the pack has no
    // such page, and a same page #anchor to this page's URI.
    private static string RewriteLinks(string line, string slug, Func<string, string?>? publicUrl)
    {
        if (!line.Contains("](/docs/", StringComparison.Ordinal) && !line.Contains("](#", StringComparison.Ordinal))
        {
            return line;
        }

        var parts = line.Split('`');
        for (var i = 0; i < parts.Length; i += 2)
        {
            parts[i] = DocsLink().Replace(parts[i], match =>
            {
                var path = match.Groups["path"].Value.Trim('/');
                var target = path.Length == 0 ? "index" : path.EndsWith("/index", StringComparison.Ordinal) ? path[..^6] : path;
                var anchor = match.Groups["anchor"].Success ? match.Groups["anchor"].Value : "";
                return $"]({publicUrl?.Invoke(target) ?? UriPrefix + target}{anchor})";
            });
            parts[i] = SamePageLink().Replace(parts[i], match => $"]({UriPrefix}{slug}{match.Groups["anchor"].Value})");
        }

        return string.Join('`', parts);
    }

    private static string AsideLabel(string kind) => kind switch
    {
        "tip" => "Tip",
        "caution" => "Caution",
        "danger" => "Danger",
        _ => "Note",
    };

    private static string WithoutInlineCode(string line) => InlineCode().Replace(line, "");

    private static List<DocSection> Sections(string markdown)
    {
        var sections = new List<DocSection>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        string? heading = null;
        string? anchor = null;
        var text = new StringBuilder();
        string? fence = null;
        foreach (var line in markdown.Split('\n'))
        {
            if (fence is not null)
            {
                if (ClosesFence(line, fence))
                {
                    fence = null;
                }
            }
            else if (OpensFence(line) is { } opened)
            {
                fence = opened;
            }
            else if (SectionHeading().Match(line) is { Success: true } match)
            {
                Flush();
                heading = PlainHeading(match.Groups["text"].Value);
                anchor = AnchorOf(heading, seen);
            }

            text.Append(line).Append('\n');
        }

        Flush();
        return sections;

        void Flush()
        {
            var body = text.ToString().Trim();
            if (body.Length > 0)
            {
                sections.Add(new DocSection(heading, anchor, body));
            }

            text.Clear();
        }
    }

    [GeneratedRegex(@"^\s{0,3}(?<marker>`{3,}|~{3,})", RegexOptions.CultureInvariant)]
    private static partial Regex FenceMarker();

    [GeneratedRegex(@"^\s*import\s+.+\s+from\s+[""'].+[""'];?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ImportLine();

    [GeneratedRegex(@"\{/\*.*?\*/\}", RegexOptions.CultureInvariant)]
    private static partial Regex OneLineComment();

    [GeneratedRegex(@"^<Sample\s+file=""(?<file>[^""]+)""(\s+title=""(?<title>[^""]+)"")?\s*/>$", RegexOptions.CultureInvariant)]
    private static partial Regex SampleTag();

    [GeneratedRegex(@"^<Starter\s+runtime=""(?<runtime>[a-z0-9]+)""\s+file=""(?<file>[^""]+)""\s*/>$", RegexOptions.CultureInvariant)]
    private static partial Regex StarterTag();

    [GeneratedRegex(@"^<ErrorList\s*/>$", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorListTag();

    [GeneratedRegex(@"</?(?<name>[A-Z][A-Za-z0-9]*)([\s/>]|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ComponentTag();

    [GeneratedRegex(@"`[^`]*`", RegexOptions.CultureInvariant)]
    private static partial Regex InlineCode();

    [GeneratedRegex(@"\]\(/docs/(?<path>[a-z0-9/-]*?)/?(?<anchor>#[A-Za-z0-9_.-]+)?\)", RegexOptions.CultureInvariant)]
    private static partial Regex DocsLink();

    [GeneratedRegex(@"\[(?<text>[^\]]*)\]\([^)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"\]\((?<anchor>#[A-Za-z0-9_.-]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex SamePageLink();

    [GeneratedRegex(@"^:::(?<kind>note|tip|caution|danger)(\[(?<title>[^\]]+)\])?$", RegexOptions.CultureInvariant)]
    private static partial Regex AsideOpen();

    [GeneratedRegex(@"^#{2,3}\s+(?<text>.+?)\s*#*\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex SectionHeading();
}
