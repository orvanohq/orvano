namespace Orvano.Cli.Core.Operations;

/// <summary>
/// Reads the values a command takes from a file or standard input (spec 0070, AC-5, AC-6). Standard input is read at
/// most once per command; a second flag asking for it is a usage error, and a command that read it is no longer
/// interactive.
/// </summary>
internal sealed class InputReader(CliHost host)
{
    private string? _stdinFlag;

    /// <summary>Whether a flag took standard input.</summary>
    public bool ReadStdin => _stdinFlag is not null;

    /// <summary>
    /// A value given inline, as <c>@&lt;file&gt;</c> or as <c>-</c>: answers the text and whether it came inline (on
    /// the command line, where a secret may not be).
    /// </summary>
    public (string Text, bool Inline) Value(string flag, string given)
    {
        if (given == "-")
        {
            return (Stdin(flag), false);
        }

        if (given.StartsWith('@'))
        {
            return (File(flag, given[1..]), false);
        }

        return (given, true);
    }

    /// <summary>A secret from a file or <c>-</c>, with one trailing newline removed (AC-6).</summary>
    public string Secret(string flag, string path)
    {
        var text = path == "-" ? Stdin(flag) : File(flag, path);
        if (text.EndsWith("\r\n", StringComparison.Ordinal))
        {
            return text[..^2];
        }

        return text.EndsWith('\n') ? text[..^1] : text;
    }

    /// <summary>Everything on standard input, once.</summary>
    public string Stdin(string flag)
    {
        if (_stdinFlag is { } first)
        {
            throw CliErrors.Usage($"Both {first} and {flag} read standard input, which can be read only once.", "Give one of them a file instead.");
        }

        _stdinFlag = flag;
        return host.In.ReadToEnd();
    }

    /// <summary>A whole file, relative to the working folder.</summary>
    public string File(string flag, string path)
    {
        if (path.Length == 0)
        {
            throw CliErrors.Usage($"{flag} needs a file name after @.");
        }

        var full = Path.GetFullPath(path, host.WorkingDirectory);
        try
        {
            return System.IO.File.ReadAllText(full);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw CliErrors.InputInvalid($"{flag}: cannot read {path}.", "Check that the file exists and that you can read it.");
        }
    }
}
