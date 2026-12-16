using System.Text;
using System.Text.Json;
using Orvano.Wire.Ids;

namespace Orvano.Cli.Commands.Server;

/// <summary>
/// Reads what a backup command inside the <c>orvano</c> image writes on stdout (spec 0092, AC-14), as it comes: one JSON
/// object a line, <c>{"stage": ...}</c> progress shown through <paramref name="onStage"/>, then one
/// <c>{"result": ...}</c> or <c>{"error": ...}</c>. A line that is not such an object is skipped, never printed.
/// </summary>
internal sealed class BackupLines(Action<string> onStage) : TextWriter
{
    private readonly StringBuilder _line = new();
    private readonly Lock _lock = new();

    public override Encoding Encoding => Encoding.UTF8;

    public JsonElement? Result { get; private set; }

    public BackupFailure? Failure { get; private set; }

    /// <summary>Whether a text is a backup ID in its one written form (<c>bkp_</c> and 26 characters).</summary>
    public static bool IsBackupId(string? text) => BackupId.TryParse(text, null, out var id) && id.ToString() == text;

    /// <summary>The progress text for a stage; an unknown name is shown as it is.</summary>
    public static string StageText(string stage) => stage switch
    {
        "verify" => "Checking the backup",
        "space" => "Checking the free disk space",
        "safety_backup" => "Taking a safety backup of what is there now",
        "database" => "Replacing the database",
        "roles" => "Making the database logins and project roles",
        "restore_dump" => "Loading the database dump",
        "files" => "Restoring the files",
        "store_check" => "Checking the file store",
        "reconcile" => "Recording the backups and the restore",
        "done" => "Done",
        "lock" => "Waiting for any backup or restore to end",
        "migrate" => "Running the database migrations",
        "record" => "Recording the upgrade",
        _ => Printable(stage),
    };

    /// <summary>A text from the image as one printable line: control characters (terminal escapes, line breaks) become spaces.</summary>
    public static string Printable(string text)
    {
        var clean = new StringBuilder(Math.Min(text.Length, 2000));
        foreach (var c in text.Length > 2000 ? text[..2000] : text)
        {
            clean.Append(char.IsControl(c) ? ' ' : c);
        }

        return clean.ToString().Trim();
    }

    public override void Write(char value)
    {
        lock (_lock)
        {
            if (value == '\n')
            {
                Take(_line.ToString());
                _line.Clear();
            }
            else if (_line.Length < 1024 * 1024)
            {
                _line.Append(value);
            }
        }
    }

    public override void Write(string? value)
    {
        foreach (var c in value ?? "")
        {
            Write(c);
        }
    }

    public override void Flush()
    {
        lock (_lock)
        {
            if (_line.Length > 0)
            {
                Take(_line.ToString());
                _line.Clear();
            }
        }
    }

    private void Take(string text)
    {
        var line = text.Trim();
        if (!line.StartsWith('{'))
        {
            return;
        }

        BackupLine? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(line, ServerJsonContext.Default.BackupLine);
        }
        catch (JsonException)
        {
            return;
        }

        if (parsed is null)
        {
            return;
        }

        if (parsed.Error is { } error)
        {
            Failure = error;
        }
        else if (parsed.Result is { ValueKind: JsonValueKind.Object } result)
        {
            Result = result.Clone();
        }
        else if (parsed.Stage is { Length: > 0 } stage)
        {
            onStage(stage);
        }
    }
}
