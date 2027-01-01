using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Server;

/// <summary>
/// The errors of <c>orvano server backup</c>, <c>backups</c> and <c>restore</c> (spec 0092, AC-16). A failure the image
/// command reports is <c>cli.backup_&lt;reason&gt;</c>, with its exit class from <see cref="ExitFor"/>.
/// </summary>
internal static class BackupErrors
{
    public const string DocsUrl = "https://orvano.dev/docs/operate/backups/";

    /// <summary>The reasons a restore stops with before it wrote its marker, so nothing was changed (AC-15).</summary>
    private static readonly HashSet<string> NothingChanged = new(StringComparer.Ordinal)
    {
        "not_found", "key_missing", "verify_failed", "newer_version", "out_of_space", "in_progress", "target_unavailable",
    };

    public static CliException Unsupported(string command, string os, string dir) =>
        new("cli.server_unsupported", $"orvano server {command} runs on the Linux server Orvano runs on; this is {os}.",
            $"Run the command on the server, as root: {ServerFolder.Command(command, dir)}", ExitCodes.Unavailable);

    public static CliException NeedsRoot(string command, string dir) =>
        new("cli.server_needs_root", $"Reading {Path.Combine(dir, ServerFolder.EnvFile)} needs root.", $"Run {ServerFolder.Command(command, dir)}.", ExitCodes.Forbidden);

    public static CliException NotSetUp(string dir) =>
        new("cli.server_not_set_up", $"{dir} holds no .env, so no Orvano was set up there.",
            $"Set it up with sudo orvano server init, or name the folder with --dir. To restore onto a new server, run orvano server init first, then put the old server's ORVANO_MASTER_KEY in {Path.Combine(dir, ServerFolder.EnvFile)}.",
            ExitCodes.NotFound);

    public static CliException Busy(string dir) =>
        new("cli.server_busy", $"Another orvano server command (init or restore) is running for {dir}.", "Wait for it to finish, then run the command again.", ExitCodes.Conflict);

    public static CliException FolderOwner(string path, string? reason) =>
        new("cli.server_backup_folder", $"The backup folder {path} could not be given to uid {BackupFolder.Owner}{(reason is null ? "." : $": {reason}")}",
            $"Run sudo chown {BackupFolder.Owner} {path}, then run the command again.", ExitCodes.Failed);

    /// <param name="where">The folder or bucket that was read.</param>
    /// <param name="unusable">How many backups it holds that cannot be restored here.</param>
    /// <param name="list">The command that lists them.</param>
    public static CliException NoUsableBackup(string where, int unusable, string list) =>
        new("cli.backup_not_found", unusable == 0 ? $"There is no backup in {where}." : $"None of the {unusable} backups in {where} can be restored here.",
            $"List them and why with {list}, or name one with --backup.", ExitCodes.NotFound, docsUrl: DocsUrl);

    public static CliException Confirmation(string command) =>
        new("cli.confirmation_required", "A restore replaces every table and file of this Orvano, so it needs your confirmation.",
            $"Run {command} --yes", ExitCodes.ConfirmationRequired);

    public static CliException NoAnswer(string detail, string? stderr, int exitCode, string dir) =>
        new("cli.backup_failed",
            $"{detail} stopped with exit code {exitCode} and no result{(stderr is null ? "." : $": {stderr}")}",
            $"See what went wrong with docker compose --project-directory {dir} logs orvano, then run the command again.",
            exitCode == 2 ? ExitCodes.Usage : ExitCodes.Failed, docsUrl: DocsUrl);

    /// <summary>The exit class for a reason the image command gives (AC-14, AC-15).</summary>
    public static int ExitFor(string reason) => reason switch
    {
        "not_found" => ExitCodes.NotFound,
        "privileges" => ExitCodes.Forbidden,
        "key_missing" or "verify_failed" or "newer_version" => ExitCodes.Invalid,
        "in_progress" or "not_empty" or "store_mismatch" => ExitCodes.Conflict,
        "target_unavailable" => ExitCodes.Unavailable,
        "bad_input" => ExitCodes.Usage,
        _ => ExitCodes.Failed,
    };

    /// <summary>
    /// A failure of <c>backup create</c>, <c>list</c> or <c>verify</c>, which change nothing on the host; <paramref name="list"/>
    /// is the command that lists the backups there are.
    /// </summary>
    public static CliException Failed(BackupFailure failure, string dir, string list)
    {
        var reason = Reason(failure.Reason);
        return new($"cli.backup_{reason}", Message(failure, reason), HintFor(reason, dir, list), ExitFor(reason), docsUrl: DocsUrl);
    }

    /// <summary>
    /// A failure of <c>backup restore</c> (AC-16): Orvano stays stopped, and the hint names what to run next, the safety
    /// backup's restore when one was taken.
    /// </summary>
    public static CliException RestoreFailed(BackupFailure failure, string rerun, string dir, string list)
    {
        var reason = Reason(failure.Reason);
        string hint;
        if (failure.SafetyBackupId is { } safety && BackupLines.IsBackupId(safety))
        {
            hint = $"Orvano stays stopped. Run {rerun} again to finish the restore, or go back to how it was with the safety backup {safety}: {ServerFolder.Command($"restore --backup {safety}", dir)}";
        }
        else if (NothingChanged.Contains(reason))
        {
            hint = $"Nothing was changed, and Orvano stays stopped. {HintFor(reason, dir, list)} Start Orvano again with {ServerFolder.Command("init", dir)} (safe to run again).";
        }
        else
        {
            hint = $"Orvano stays stopped. Run {rerun} again to finish the restore, or remove the restore marker without restoring with {ServerFolder.Command("restore --abandon", dir)}.";
        }

        var message = Message(failure, reason);
        if (failure.SafetyBackupId is { } id && BackupLines.IsBackupId(id))
        {
            message += $" Safety backup: {id}.";
        }

        return new($"cli.backup_{reason}", message, hint, ExitFor(reason), docsUrl: DocsUrl);
    }

    private static string Reason(string? reason) =>
        reason is { Length: > 0 and <= 40 } && reason.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_') ? reason : "failed";

    private static string Message(BackupFailure failure, string reason) =>
        failure.Message is { Length: > 0 } message ? BackupLines.Printable(message) : $"The backup command failed ({reason}).";

    private static string HintFor(string reason, string dir, string list) => reason switch
    {
        "not_found" => $"List the backups with {list}.",
        "key_missing" => "Put the master key the backup was made under in .env (ORVANO_MASTER_KEY, or ORVANO_PREVIOUS_MASTER_KEYS beside the current one), then run the command again.",
        "verify_failed" => "The backup is damaged or was changed. Pick another one with --backup.",
        "newer_version" => "Install the Orvano version that made the backup, restore, then upgrade.",
        "out_of_space" => "Free up disk space on the server, then run the command again.",
        "in_progress" => "Another backup or restore is running. Wait for it to finish, then run the command again.",
        "target_unavailable" => "Check the backup target (the folder, or the S3 settings in .env), then run the command again.",
        _ => $"See what went wrong with docker compose --project-directory {dir} logs orvano, then run the command again.",
    };
}
