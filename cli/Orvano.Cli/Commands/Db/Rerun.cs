using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Db;

/// <summary>
/// The command a refusal tells you to run (spec 0104, AC-1 to AC-3): the one that ran, with the flags it was given, and
/// what was missing. Every value is quoted for a shell when it needs to be, a name from a migration file above all.
/// </summary>
/// <param name="context">The run, for <c>--url</c> and <c>--project</c>.</param>
/// <param name="command">The command, such as <c>orvano db migrate up</c>.</param>
/// <param name="flags">Its own flags in the order they show, each with its value or <see langword="null"/>.</param>
internal sealed class Rerun(CliContext context, string command, IEnumerable<(string Flag, string? Value)> flags)
{
    private readonly List<(string Flag, string? Value)> _flags = [.. flags];

    /// <summary>The command without a flag, for a sentence.</summary>
    public string Command { get; } = command;

    /// <summary>The whole command, with <c>--confirm</c> for each name.</summary>
    public string With(IEnumerable<string> names)
    {
        var parts = new List<string> { Command };
        void Add(string flag, string? value) => parts.Add(value is null ? flag : $"{flag} {Quote(value)}");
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

    private static string Quote(string value)
    {
        // Nothing invisible reaches the terminal; such a value fits no table or project anyway.
        var shown = string.Concat(value.EnumerateRunes().Select(MigrationChanges.Escape));
        return shown.Length > 0 && shown.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '/' or ':' or '@' or ',' or '+')
            ? shown
            : $"'{shown.Replace("'", "'\\''", StringComparison.Ordinal)}'";
    }
}
