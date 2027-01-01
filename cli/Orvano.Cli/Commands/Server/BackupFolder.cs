using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Server;

/// <summary>
/// The host folder of the local backup target (spec 0092, AC-16, AC-23): <c>ORVANO_BACKUP_PATH</c> from <c>.env</c>, else
/// <c>/opt/orvano/backups</c>, the same rule as Compose's <c>${ORVANO_BACKUP_PATH:-/opt/orvano/backups}</c>. It is
/// <c>0700</c> and owned by <c>1654:1654</c>, the <c>orvano</c> image's user, which cannot start without writing there.
/// </summary>
internal static class BackupFolder
{
    public const string Default = "/opt/orvano/backups";

    /// <summary>The image's user and group (<c>$APP_UID</c> of the .NET chiseled images).</summary>
    public const string Owner = "1654:1654";

    /// <summary>The folder Compose mounts: a relative value is relative to the server folder, as Compose reads it.</summary>
    public static string Resolve(ServerFolder folder, IReadOnlyDictionary<string, string> env)
    {
        if (env.GetValueOrDefault(ServerEnv.BackupPath) is not { Length: > 0 } value)
        {
            return Default;
        }

        var path = Path.IsPathFullyQualified(value) ? value : Path.Combine(folder.Dir, value);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    /// <summary>
    /// Refuses a backup folder that is the server folder, one above it, or one the CLI keeps files in: it belongs to the
    /// image's user (<see cref="Owner"/>), and those files belong to root.
    /// </summary>
    public static void RefuseShared(ServerFolder folder, IReadOnlyDictionary<string, string> env)
    {
        var path = Resolve(folder, env);
        string[] own = [UpgradeFiles.PreviousFolder, UpgradeFiles.StagingFolder];
        if (Holds(path, folder.Dir) || own.Any(name => Holds(Path.Combine(folder.Dir, name), path)))
        {
            throw CliErrors.InputInvalid($"The backup folder {path} is not a folder of its own: this server's own files are kept there.",
                $"Set {ServerEnv.BackupPath} in {folder.EnvPath} to a folder that holds only backups, such as {Path.Combine(folder.Dir, ServerFolder.BackupsFolder)}, and move any bkp_... folders into it.");
        }
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="parent"/> or lies under it.</summary>
    private static bool Holds(string parent, string path) =>
        path == parent || path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>
    /// Makes the folder when it is missing and sets its mode (<c>0700</c>, whatever the umask) and its owner
    /// (<see cref="Owner"/>) every time, so a rerun repairs them: the folder is Orvano's own. A link is refused. Answers whether it made the folder.
    /// </summary>
    public static async Task<bool> EnsureAsync(CliHost host, string path, CancellationToken cancellationToken)
    {
        if (new FileInfo(path).LinkTarget is not null)
        {
            throw CliErrors.InputInvalid($"The backup folder {path} is a link.", $"Make {path} a real folder, or point ORVANO_BACKUP_PATH in .env at one.");
        }

        if (File.Exists(path))
        {
            throw CliErrors.InputInvalid($"The backup folder {path} is a file.", $"Move the file away, or point ORVANO_BACKUP_PATH in .env at a folder.");
        }

        var made = !Directory.Exists(path);
        if (made)
        {
            Directory.CreateDirectory(path);
        }

        if (host.UnixModes && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, ServerFolder.FolderMode);
        }

        // An argument list, never a shell; the path is absolute, so it is never read as an option.
        var chown = await host.RunProcess(new ProcessRun("chown", [Owner, path], KeepVariable: DockerChecks.KeepVariable), cancellationToken).ConfigureAwait(false);
        if (!chown.Succeeded)
        {
            throw BackupErrors.FolderOwner(path, DockerChecks.FirstLine(chown.Error));
        }

        return made;
    }
}
