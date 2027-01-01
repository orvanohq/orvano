using System.Text;
using System.Text.RegularExpressions;
using Orvano.Wire.Skills;

namespace Orvano.Cli.Commands.Skills;

/// <summary>Where the block sits in an <c>AGENTS.md</c>.</summary>
internal enum BlockShape
{
    /// <summary>No start line: the block is appended.</summary>
    Missing,

    /// <summary>One well formed start line and one end line after it.</summary>
    Present,

    /// <summary>Two starts, a start with no end, an end before the start, or a start line off its shape.</summary>
    Broken,
}

/// <summary>Where the block is in a file's raw text, by character offsets (the text outside never changes).</summary>
/// <param name="Shape">The block's shape.</param>
/// <param name="Start">The offset of the first start line.</param>
/// <param name="End">The offset just past the last end line and its line break, or the text's end.</param>
/// <param name="Current">The normalized start line plus the text up to the end line, for "same text".</param>
/// <param name="Edited">For a present block: whether the inner text's digest differs from the start line's.</param>
internal sealed record BlockPlace(BlockShape Shape, int Start, int End, string Current, bool Edited);

/// <summary>
/// The Orvano skills block in <c>AGENTS.md</c> (spec 0078, AC-14): a start line with version and digest, one line per
/// skill, and an end line. Only the text from the start line to the end line is ever changed.
/// </summary>
internal static partial class AgentsBlock
{
    public const string StartPrefix = "<!-- orvano-skills:start";
    public const string EndLine = "<!-- orvano-skills:end -->";

    /// <summary>The block's lines between start and end, each ending in <c>\n</c>.</summary>
    public static string Body(SkillPack pack)
    {
        var body = new StringBuilder();
        body.Append("## Orvano skills\n\n");
        body.Append("This project uses Orvano. Before you work on a part below, read its skill in .agents/skills/<name>/SKILL.md and follow it.\n\n");
        foreach (var skill in pack.Skills)
        {
            body.Append("- ").Append(skill.Name).Append(": ").Append(skill.Description).Append('\n');
        }

        return body.ToString();
    }

    /// <summary>The whole block, from the start line to the end line and its line break.</summary>
    public static string Build(SkillPack pack, string version)
    {
        var body = Body(pack);
        return $"{StartPrefix} version=\"{version}\" digest=\"sha256:{SkillStamp.Digest(body)}\" -->\n{body}{EndLine}\n";
    }

    /// <summary>Finds the block in <paramref name="raw"/> (the file as read, byte order mark and line endings kept).</summary>
    public static BlockPlace Locate(string raw)
    {
        var starts = new List<(int Offset, string Line)>();
        var ends = new List<(int Offset, int After)>();
        var offset = 0;
        while (offset < raw.Length)
        {
            var newline = raw.IndexOf('\n', offset);
            var after = newline < 0 ? raw.Length : newline + 1;
            var line = raw[offset..(newline < 0 ? raw.Length : newline)].TrimEnd('\r');
            if (line.Length > 0 && line[0] == '﻿')
            {
                line = line[1..];
            }

            if (line.StartsWith(StartPrefix, StringComparison.Ordinal))
            {
                starts.Add((offset, line));
            }
            else if (line.Trim() == EndLine)
            {
                ends.Add((offset, after));
            }

            offset = after;
        }

        if (starts.Count == 0)
        {
            return new BlockPlace(BlockShape.Missing, raw.Length, raw.Length, "", false);
        }

        var first = starts[0];
        var endsAfter = ends.Where(e => e.Offset > first.Offset).ToList();
        var last = endsAfter.Count > 0 ? endsAfter[^1].After : raw.Length;
        var startLine = StartLine().Match(first.Line);
        if (starts.Count > 1 || ends.Count != 1 || ends[0].Offset < first.Offset || !startLine.Success)
        {
            return new BlockPlace(BlockShape.Broken, first.Offset, last, "", true);
        }

        var innerStart = raw.IndexOf('\n', first.Offset) + 1;
        var inner = SkillPack.Normalize(raw[innerStart..ends[0].Offset]);
        var edited = SkillStamp.Digest(inner) != startLine.Groups[1].Value;
        return new BlockPlace(BlockShape.Present, first.Offset, ends[0].After, first.Line + "\n" + inner, edited);
    }

    [GeneratedRegex("^<!-- orvano-skills:start version=\"[^\"]*\" digest=\"sha256:([0-9a-f]{64})\" -->\\z", RegexOptions.CultureInvariant)]
    private static partial Regex StartLine();
}
