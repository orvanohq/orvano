using System.Globalization;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Db;

/// <summary>
/// The command a refusal tells you to run (spec 0104, AC-1 to AC-3): the one that ran, with the flags it was given, and
/// what was missing. Every value is quoted for a shell when it needs to be, a name from a migration file above all.
/// </summary>
/// <param name="context">The run, for <c>--url</c> and <c>--project</c>.</param>
/// <param name="command">The command, such as <c>orvano db migrate up</c>.</param>
/// <param name="flags">Its own flags in the order they show, each with its value or <see langword="null"/>.</param>
/// <param name="first">What to run before it, as the start of the sentence, or nothing.</param>
internal sealed class Rerun(CliContext context, string command, IEnumerable<(string Flag, string? Value)> flags, string first = "")
{
    private readonly List<(string Flag, string? Value)> _flags = [.. flags];

    /// <summary>The command without a flag, for a sentence.</summary>
    public string Command { get; } = command;

    /// <summary>The whole command, with <c>--confirm</c> for each name.</summary>
    public string With(IEnumerable<string> names)
    {
        var parts = new List<string> { first + Command };
        void Add(string flag, string? value) => parts.Add(value is null ? flag : $"{flag} {Quote(value, OperatingSystem.IsWindows())}");
        if (context.UrlFlag is { Length: > 0 } url)
        {
            Add("--url", url);
        }

        if (context.ProjectFlag is { Length: > 0 } project)
        {
            Add("--project", project);
        }

        _flags.ForEach(f => Add(f.Flag, f.Value));
        foreach (var name in names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            Add("--confirm", name);
        }

        return string.Join(' ', parts);
    }

    /// <summary>
    /// The value as one word of a shell. Single quotes on Unix. On Windows double quotes, the one pair both PowerShell
    /// and cmd.exe know, with every character either of them still acts on inside a pair spelled out as
    /// <c>\uXXXX</c>, like a character nobody can see: no name or project holds one, and nothing in a file may run.
    /// </summary>
    internal static string Quote(string value, bool windows)
    {
        var shown = string.Concat(value.EnumerateRunes().Select(r => windows && r.Value is ('"' or '$' or '`' or '%' or '!' or (>= 0x201C and <= 0x201E))
            ? string.Create(CultureInfo.InvariantCulture, $"\\u{r.Value:X4}")
            : MigrationChanges.Escape(r)));
        return shown.Length > 0 && shown.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '/' or ':' or '@' or ',' or '+') ? shown
            : windows ? $"\"{shown}{(shown.EndsWith('\\') ? "\\" : "")}\""
            : $"'{shown.Replace("'", "'\\''", StringComparison.Ordinal)}'";
    }
}
