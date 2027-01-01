using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Orvano.Wire.Skills;

/// <summary>One Orvano skill (spec 0078): an Agent Skills <c>SKILL.md</c> as written in the repo's <c>skills/</c> folder.</summary>
/// <param name="Name">The skill's name, equal to its folder, such as <c>orvano-quickstart</c>.</param>
/// <param name="Description">The front matter's one line description: what the skill does and when to use it.</param>
/// <param name="Markdown">The whole <c>SKILL.md</c>, front matter included, with <c>\n</c> line endings and no stamp.</param>
public sealed record Skill(string Name, string Description, string Markdown);

/// <summary>The skill name rules (spec 0078, AC-2).</summary>
public static partial class SkillNames
{
    // The exported text ends in $, the check in \z: in .NET $ also matches before a last line feed.
    private const string Text = "^orvano-[a-z0-9]+(-[a-z0-9]+)*";

    /// <summary>The name grammar: <c>orvano-</c> and lowercase words joined by <c>-</c>.</summary>
    public const string Pattern = Text + "$";

    /// <summary>The longest name.</summary>
    public const int MaxLength = 64;

    /// <summary>The prefix of every skill's resource URI.</summary>
    public const string UriPrefix = "orvano://skills/";

    /// <summary>Whether <paramref name="name"/> follows the grammar and length.</summary>
    public static bool IsValid(string? name) => name is { Length: > 0 and <= MaxLength } && Grammar().IsMatch(name);

    /// <summary>The resource URI of the skill <paramref name="name"/>.</summary>
    public static string UriOf(string name) => UriPrefix + name;

    [GeneratedRegex(Text + "\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Grammar();
}

/// <summary>
/// The skills built into an assembly (spec 0078, AC-8): every embedded resource named <c>skills/&lt;name&gt;/SKILL.md</c>.
/// The CLI and the Ai module each embed the repo's <c>skills/</c> folder and read it through this one reader. Pure: no file
/// system and no network.
/// </summary>
public sealed class SkillPack
{
    /// <summary>The logical name prefix of every embedded skill.</summary>
    public const string ResourcePrefix = "skills/";

    /// <summary>The file name of a skill.</summary>
    public const string FileName = "SKILL.md";

    private readonly Dictionary<string, Skill> _byName;

    private SkillPack(IReadOnlyList<Skill> skills)
    {
        Skills = skills;
        _byName = skills.ToDictionary(s => s.Name, StringComparer.Ordinal);
    }

    /// <summary>Every skill, in ordinal name order.</summary>
    public IReadOnlyList<Skill> Skills { get; }

    /// <summary>The skill named <paramref name="name"/>, or null.</summary>
    public Skill? Find(string? name) => name is null ? null : _byName.GetValueOrDefault(name);

    /// <summary>The skills embedded in <paramref name="assembly"/>. A skill whose front matter cannot be read stops the read.</summary>
    public static SkillPack FromAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            var key = resource.Replace('\\', '/');
            if (!key.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(resource) ?? throw new InvalidOperationException($"The embedded file {resource} cannot be read.");
            using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
            files[key[ResourcePrefix.Length..]] = reader.ReadToEnd();
        }

        return FromFiles(files);
    }

    /// <summary>
    /// A pack over <paramref name="files"/>, keyed by their path under <c>skills/</c> (<c>orvano-x/SKILL.md</c>). Files that
    /// are not a <c>SKILL.md</c> one folder deep are ignored.
    /// </summary>
    public static SkillPack FromFiles(IReadOnlyDictionary<string, string> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var skills = new List<Skill>();
        foreach (var (path, text) in files)
        {
            var parts = path.Split('/');
            if (parts.Length != 2 || parts[1] != FileName)
            {
                continue;
            }

            var markdown = Normalize(text);
            var front = SkillFrontMatter.Parse(markdown)
                ?? throw new InvalidOperationException($"The skill {parts[0]} has no front matter.");
            var name = front.Get("name") ?? throw new InvalidOperationException($"The skill {parts[0]} has no name.");
            if (name != parts[0] || !SkillNames.IsValid(name))
            {
                throw new InvalidOperationException($"The skill in {parts[0]} is named {name}; a name must match its folder and {SkillNames.Pattern}.");
            }

            skills.Add(new Skill(name, front.Get("description") ?? "", markdown));
        }

        skills.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return new SkillPack(skills);
    }

    /// <summary>The text with a byte order mark dropped and <c>\r\n</c> turned into <c>\n</c>.</summary>
    public static string Normalize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var trimmed = text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
        return trimmed.Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}

/// <summary>
/// A <c>SKILL.md</c>'s front matter (spec 0078, "Skill format"): the lines between the opening <c>---</c> line and the next
/// <c>---</c> line. Only top level <c>key: value</c> lines are read; a quoted value loses its quotes.
/// </summary>
/// <param name="Lines">The front matter's lines, without the two <c>---</c> lines.</param>
/// <param name="EndLine">The index of the closing <c>---</c> line in the file's lines.</param>
public sealed record SkillFrontMatter(IReadOnlyList<string> Lines, int EndLine)
{
    /// <summary>The front matter of <paramref name="markdown"/> (normalized), or null when it does not open with one.</summary>
    public static SkillFrontMatter? Parse(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var lines = markdown.Split('\n');
        if (lines.Length < 2 || lines[0] != "---")
        {
            return null;
        }

        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i] == "---")
            {
                return new SkillFrontMatter(lines[1..i], i);
            }
        }

        return null;
    }

    /// <summary>The top level keys, in order.</summary>
    public IEnumerable<string> Keys =>
        Lines.Where(l => l.Length > 0 && l[0] != ' ' && l[0] != '#' && l.Contains(':', StringComparison.Ordinal))
            .Select(l => l[..l.IndexOf(':', StringComparison.Ordinal)]);

    /// <summary>The value of the top level <paramref name="key"/>, or null.</summary>
    public string? Get(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var prefix = key + ":";
        foreach (var line in Lines)
        {
            if (!line.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var value = line[prefix.Length..].Trim();
            return value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\''))
                ? value[1..^1]
                : value;
        }

        return null;
    }
}
