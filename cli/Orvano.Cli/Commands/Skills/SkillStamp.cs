using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Orvano.Wire.Skills;

namespace Orvano.Cli.Commands.Skills;

/// <summary>What a file's stamp says (spec 0078, "Stamp").</summary>
/// <param name="Valid">Whether the front matter ends with exactly the three stamp lines and holds no other.</param>
/// <param name="Edited">Whether a valid stamp's digest differs from the text's own (someone changed the file).</param>
internal readonly record struct StampState(bool Valid, bool Edited);

/// <summary>
/// The installed copy's stamp (spec 0078, AC-12): <c>metadata:</c>, <c>orvano-version</c> and <c>orvano-digest</c> at the
/// end of the front matter, the digest over the text without its own line.
/// </summary>
internal static partial class SkillStamp
{
    /// <summary>The text an install writes: <paramref name="markdown"/> with the stamp for <paramref name="version"/>.</summary>
    public static string Apply(string markdown, string version)
    {
        var text = SkillPack.Normalize(markdown);
        var front = SkillFrontMatter.Parse(text) ?? throw new InvalidOperationException("A skill in the pack has no front matter.");
        var lines = text.Split('\n').ToList();
        lines.InsertRange(front.EndLine, ["metadata:", $"  orvano-version: \"{version}\""]);
        var digest = Digest(string.Join('\n', lines));
        lines.Insert(front.EndLine + 2, $"  orvano-digest: \"sha256:{digest}\"");
        return string.Join('\n', lines);
    }

    /// <summary>Reads the stamp of <paramref name="text"/>, normalized first.</summary>
    public static StampState Read(string text)
    {
        var normalized = SkillPack.Normalize(text);
        var front = SkillFrontMatter.Parse(normalized);
        if (front is null || front.Lines.Count < 3)
        {
            return default;
        }

        var lines = front.Lines;
        var count = lines.Count;
        var digest = DigestLine().Match(lines[count - 1]);
        if (lines[count - 3] != "metadata:" || !VersionLine().IsMatch(lines[count - 2]) || !digest.Success
            || lines.Take(count - 3).Any(l => l.StartsWith("metadata:", StringComparison.Ordinal) || l.StartsWith("  orvano-", StringComparison.Ordinal)))
        {
            return default;
        }

        var fileLines = normalized.Split('\n').ToList();
        fileLines.RemoveAt(front.EndLine - 1);
        return new StampState(true, Digest(string.Join('\n', fileLines)) != digest.Groups[1].Value);
    }

    /// <summary>Lowercase hex SHA-256 of the UTF-8 bytes of <paramref name="text"/>.</summary>
    public static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [GeneratedRegex("^  orvano-version: \"[^\"]*\"\\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionLine();

    [GeneratedRegex("^  orvano-digest: \"sha256:([0-9a-f]{64})\"\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DigestLine();
}
