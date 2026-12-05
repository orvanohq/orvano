using System.Text;
using Orvano.SdkGen.Contract;

namespace Orvano.SdkGen.Targets;

/// <summary>
/// Contract text in generated code: doc comments and string literals, always escaped for the language, so no summary
/// or code can change the code around it (spec 0015, "Security model").
/// </summary>
internal static class CodeText
{
    /// <summary>
    /// The doc lines of an operation, in order: summary, description, role, scope, the secret warning, the error codes.
    /// An empty string is an empty comment line.
    /// </summary>
    public static IReadOnlyList<string> OperationDoc(OperationRecord operation, IEnumerable<string>? extra = null)
    {
        var blocks = new List<IReadOnlyList<string>> { Lines(operation.Summary), Lines(operation.Description) };
        var notes = new List<string>();
        if (operation.Role is { Length: > 0 } role)
        {
            notes.Add($"Needs the role {role}.");
        }

        if (operation.Scope is { Length: > 0 } scope && scope != "none")
        {
            notes.Add($"Needs the scope {scope}.");
        }

        if (operation.SecretResponse)
        {
            notes.Add("Shows a secret once. Do not log or store the answer.");
        }

        if (operation.Errors.Count > 0)
        {
            notes.Add("Errors: " + string.Join(", ", operation.Errors.Select(c => $"`{c}`")) + ".");
        }

        blocks.Add(notes);
        if (extra is not null)
        {
            blocks.Add([.. extra]);
        }

        return Join(blocks);
    }

    /// <summary>Joins blocks of lines with one empty line between the blocks that are not empty.</summary>
    public static IReadOnlyList<string> Join(IEnumerable<IReadOnlyList<string>> blocks)
    {
        var result = new List<string>();
        foreach (var block in blocks.Where(b => b.Count > 0))
        {
            if (result.Count > 0)
            {
                result.Add("");
            }

            result.AddRange(block);
        }

        return result;
    }

    /// <summary>Contract text as lines: a line break starts a new line, a blank line stays an empty line, ends are trimmed.</summary>
    public static IReadOnlyList<string> Lines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(l => l.TrimEnd()).ToList();
        while (lines.Count > 0 && lines[0].Length == 0)
        {
            lines.RemoveAt(0);
        }

        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var result = new List<string>();
        foreach (var line in lines)
        {
            if (line.Length == 0 && result.Count > 0 && result[^1].Length == 0)
            {
                continue;
            }

            result.Add(line);
        }

        return result;
    }

    /// <summary>A TypeScript doc block as lines without indent: <c>/** one line */</c>, or <c>/**</c>, <c> * …</c>, <c> */</c>.</summary>
    public static IReadOnlyList<string> TsDoc(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0)
        {
            return [];
        }

        var escaped = lines.Select(l => l.Replace("*/", "*\\/", StringComparison.Ordinal)).ToList();
        if (escaped.Count == 1)
        {
            return [$"/** {escaped[0]} */"];
        }

        return ["/**", .. escaped.Select(l => l.Length == 0 ? " *" : " * " + l), " */"];
    }

    /// <summary>A Dart doc comment as lines without indent: <c>/// …</c>, and <c>///</c> for an empty line.</summary>
    public static IReadOnlyList<string> DartDoc(IReadOnlyList<string> lines) =>
        [.. lines.Select(l => l.Length == 0 ? "///" : "/// " + l)];

    /// <summary>A TypeScript string literal in double quotes.</summary>
    public static string TsString(string value)
    {
        var builder = new StringBuilder("\"");
        foreach (var c in value)
        {
            builder.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\u2028' => "\\u2028",
                '\u2029' => "\\u2029",
                _ when c < ' ' => $"\\u{(int)c:x4}",
                _ => c.ToString(),
            });
        }

        return builder.Append('"').ToString();
    }

    /// <summary>Text for inside a TypeScript template literal.</summary>
    public static string TsTemplatePart(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal)
            .Replace("${", "\\${", StringComparison.Ordinal);

    /// <summary>A Dart string literal in single quotes.</summary>
    public static string DartString(string value) => "'" + DartStringPart(value) + "'";

    /// <summary>Text for inside a Dart single quoted string.</summary>
    public static string DartStringPart(string value)
    {
        var builder = new StringBuilder();
        foreach (var c in value)
        {
            builder.Append(c switch
            {
                '\'' => "\\'",
                '\\' => "\\\\",
                '$' => "\\$",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when c < ' ' => $"\\u{{{(int)c:x}}}",
                _ => c.ToString(),
            });
        }

        return builder.ToString();
    }

    /// <summary>The parts of a path: fixed text and <c>{name}</c> parameters, in order.</summary>
    public static IReadOnlyList<(string Text, bool IsParameter)> PathParts(string path)
    {
        var parts = new List<(string, bool)>();
        var i = 0;
        while (i < path.Length)
        {
            var open = path.IndexOf('{', i);
            if (open < 0)
            {
                parts.Add((path[i..], false));
                break;
            }

            if (open > i)
            {
                parts.Add((path[i..open], false));
            }

            var close = path.IndexOf('}', open);
            parts.Add((path[(open + 1)..close], true));
            i = close + 1;
        }

        return parts;
    }
}
