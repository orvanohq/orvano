using System.Text;
using Orvano.Cli.Core;
using Orvano.Wire.Sandbox;

namespace Orvano.Cli.Commands.Init;

/// <summary>What <c>init</c> does with one file (spec 0079, *Result*).</summary>
internal enum FileAction
{
    Create,
    Update,
    Replace,
    Unchanged,
    Kept,
    Skip,
}

/// <summary>
/// One file <c>init</c> plans to write, worked out before anything changes: where, what, and what was there when it looked
/// (so a file changed meanwhile is caught, AC-20).
/// </summary>
internal sealed class PlannedFile(string path, FileAction action, byte[]? content, string? reason = null)
{
    /// <summary>The path from the root, with <c>/</c> separators.</summary>
    public string Path { get; } = path;

    public FileAction Action { get; set; } = action;

    /// <summary>The bytes to write; <see langword="null"/> for a file that is kept, skipped or unchanged.</summary>
    public byte[]? Content { get; set; } = content;

    /// <summary>Why a file is skipped (<c>exists</c>, <c>not_plain_json</c>, …).</summary>
    public string? Reason { get; set; } = reason;

    /// <summary>The bytes the file held when planned; <see langword="null"/> when it did not exist.</summary>
    public byte[]? Before { get; set; }

    /// <summary>What to add by hand when the file is skipped (an MCP entry, a TOML table).</summary>
    public string? Manual { get; set; }

    /// <summary>A note shown with the line, such as "the new project's setup".</summary>
    public string? Note { get; set; }

    /// <summary>The action word in a result: past tense for a real run, the plain verb for a dry run.</summary>
    public string Word(bool dryRun) => (Action, dryRun) switch
    {
        (FileAction.Create, false) => "created",
        (FileAction.Update, false) => "updated",
        (FileAction.Replace, false) => "replaced",
        (FileAction.Skip, false) => "skipped",
        (FileAction.Create, true) => "create",
        (FileAction.Update, true) => "update",
        (FileAction.Replace, true) => "replace",
        (FileAction.Skip, true) => "skip",
        (FileAction.Unchanged, _) => "unchanged",
        _ => "kept",
    };
}

/// <summary>
/// The file rules every <c>init</c> write follows (spec 0079, AC-20): paths stay inside the root and never pass through a
/// link, each file goes through a temporary file and a move, a create never replaces a file that appeared meanwhile, and an
/// update or replace first checks the file still holds what was planned.
/// </summary>
internal static class FilePlan
{
    /// <summary>The full path of <paramref name="relative"/> under <paramref name="root"/>, or <c>cli.unsafe_path</c>.</summary>
    public static string FullPath(string root, string relative)
    {
        var segments = relative.Split('/');
        if (relative.Length == 0 || System.IO.Path.IsPathRooted(relative) || relative.Contains('\\', StringComparison.Ordinal)
            || segments.Any(s => s.Length == 0 || s == "." || s == ".."))
        {
            throw CliErrors.UnsafePath(relative);
        }

        return System.IO.Path.Combine([root, .. segments]);
    }

    /// <summary>
    /// Refuses a path whose folders between the root and the file hold a link (on Windows, any reparse point) or a plain
    /// file, before anything is written. The root itself may be a link (<c>/tmp</c> on macOS is one).
    /// </summary>
    public static void CheckFolders(string root, string relative)
    {
        var segments = relative.Split('/');
        var current = root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = System.IO.Path.Combine(current, segments[i]);
            if (IsLink(current))
            {
                throw CliErrors.UnsafePath(string.Join('/', segments.Take(i + 1)));
            }

            if (File.Exists(current))
            {
                throw CliErrors.FolderIsFile(string.Join('/', segments.Take(i + 1)));
            }

            if (!Directory.Exists(current))
            {
                return;
            }
        }
    }

    /// <summary>Checks a template path with the shared archive rules (<see cref="SourcePaths"/>).</summary>
    public static void CheckTemplatePaths(IEnumerable<string> paths)
    {
        var rules = new SourcePaths(10_000);
        foreach (var path in paths)
        {
            // AddFile takes a path Clean already accepted; a path Clean changes or refuses is not a template path.
            if (SourcePaths.Clean(path) != path)
            {
                throw CliErrors.UnsafePath(path);
            }

            try
            {
                rules.CountEntry();
                rules.AddFile(path);
            }
            catch (SourcePathException)
            {
                throw CliErrors.UnsafePath(path);
            }
        }
    }

    /// <summary>Whether something exists at <paramref name="path"/> that is a link or a reparse point (a dangling link counts).</summary>
    public static bool IsLink(string path)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget is not null)
        {
            return true;
        }

        return (info.Exists || Directory.Exists(path)) && info.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    /// <summary>What is at a path: nothing, a file (with its bytes), a folder or a link.</summary>
    public static (bool Exists, bool IsFile, bool Link, byte[]? Bytes) Look(string full)
    {
        if (IsLink(full))
        {
            return (true, false, true, null);
        }

        if (Directory.Exists(full))
        {
            return (true, false, false, null);
        }

        return File.Exists(full) ? (true, true, false, File.ReadAllBytes(full)) : (false, false, false, null);
    }

    /// <summary>
    /// Writes one planned file. A create moves its temporary file without replacing anything; an update or replace checks
    /// the target still holds the planned bytes and keeps its Unix mode.
    /// </summary>
    public static void Write(string root, PlannedFile file)
    {
        if (file.Content is null || file.Action is not (FileAction.Create or FileAction.Update or FileAction.Replace))
        {
            return;
        }

        var full = FullPath(root, file.Path);
        CheckFolders(root, file.Path);
        var folder = System.IO.Path.GetDirectoryName(full)!;
        string? temporary = null;
        try
        {
            Directory.CreateDirectory(folder);
            var now = Look(full);
            UnixFileMode? mode = null;
            if (file.Before is null)
            {
                if (now.Exists && !(file.Action == FileAction.Replace && now.Link))
                {
                    throw CliErrors.ChangedMeanwhile(file.Path);
                }
            }
            else
            {
                if (!now.IsFile || !now.Bytes!.AsSpan().SequenceEqual(file.Before))
                {
                    throw CliErrors.ChangedMeanwhile(file.Path);
                }

                if (!OperatingSystem.IsWindows())
                {
                    mode = File.GetUnixFileMode(full);
                }
            }

            temporary = System.IO.Path.Combine(folder, $".{System.IO.Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
            using (var stream = CreateTemporary(temporary, mode))
            {
                stream.Write(file.Content);
            }

            if (mode is { } keep && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temporary, keep);
            }

            if (file.Before is null && !now.Link)
            {
                // No overwrite: a file that appeared since the check is a conflict, not something to replace.
                try
                {
                    File.Move(temporary, full, overwrite: false);
                }
                catch (IOException) when (File.Exists(full) || Directory.Exists(full))
                {
                    throw CliErrors.ChangedMeanwhile(file.Path);
                }
            }
            else
            {
                // Replacing a link replaces the link itself; the move never follows it.
                File.Move(temporary, full, overwrite: true);
            }

            temporary = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw CliErrors.WriteFailed(file.Path, e.Message);
        }
        finally
        {
            if (temporary is not null && File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    /// <summary>
    /// A new temporary file. One that will replace a file whose mode is <paramref name="kept"/> starts with no more than
    /// its owner's read and write, and gets the whole mode once it is written; any other starts with the default mode.
    /// </summary>
    internal static FileStream CreateTemporary(string path, UnixFileMode? kept)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (kept is { } mode && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return new FileStream(path, options);
    }

    /// <summary>UTF-8 without a byte order mark.</summary>
    public static byte[] Utf8(string text) => new UTF8Encoding(false).GetBytes(text);
}
