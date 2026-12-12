using System.Text;
using Orvano.Wire.Functions;

namespace Orvano.Modules.Functions.Builds;

/// <summary>How a log line is stored (spec 0055, AC-8).</summary>
internal static class BuildLogText
{
    public const int MaxLineBytes = 16_384;

    public const string Truncated = "log truncated";

    /// <summary>
    /// The line with each NUL and each lone UTF-16 surrogate replaced by U+FFFD, then cut to at most 16,384 UTF-8 bytes
    /// on a character boundary. Nothing else changes: control characters and colour codes stay.
    /// </summary>
    public static string Clean(string? line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return "";
        }

        var builder = new StringBuilder(line.Length);
        var bytes = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            string piece;
            if (char.IsHighSurrogate(c) && i + 1 < line.Length && char.IsLowSurrogate(line[i + 1]))
            {
                piece = line.Substring(i, 2);
                i++;
            }
            else if (c == '\0' || char.IsSurrogate(c))
            {
                piece = "�";
            }
            else
            {
                piece = c.ToString();
            }

            var size = Encoding.UTF8.GetByteCount(piece);
            if (bytes + size > MaxLineBytes)
            {
                break;
            }

            bytes += size;
            builder.Append(piece);
        }

        return builder.ToString();
    }

    public static FunctionBuildLogSource Source(string? stream) => stream switch
    {
        "stderr" => FunctionBuildLogSource.Stderr,
        "system" => FunctionBuildLogSource.System,
        _ => FunctionBuildLogSource.Stdout,
    };
}
