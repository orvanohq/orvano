using System.Text.RegularExpressions;
using Orvano.Cli.Commands.Dev;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Server;

/// <summary>
/// The server folder (spec 0089, AC-10, AC-16): its files, the lock that keeps two runs apart, what counts as empty,
/// and the writes (a new temporary file, its mode set, then a move; never through a link).
/// </summary>
internal sealed partial class ServerFolder(CliHost host, string dir)
{
    public const string DefaultDir = "/opt/orvano";
    public const string EnvFile = ".env";
    public const string ComposeFile = "compose.yaml";
    public const string CaddyFile = "Caddyfile";
    public const string LockFile = ".init.lock";

    /// <summary>The backup folder a fresh install makes inside this one and names in <c>.env</c> (spec 0092, AC-23).</summary>
    public const string BackupsFolder = "backups";


    public const UnixFileMode FolderMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    public const UnixFileMode SecretMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    public const UnixFileMode SharedMode = SecretMode | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    [GeneratedRegex(@"^(\.env|compose\.yaml|Caddyfile|upgrade\.json|\.orvano-release\.json|upgrade\.env)\.[0-9a-f]{32}\.tmp\z", RegexOptions.CultureInvariant)]
    private static partial Regex OwnTemp();

    public string Dir { get; } = dir;

    /// <summary>The host the folder's writes go through (modes, clock).</summary>
    public CliHost Host => host;

    /// <summary>An <c>orvano server</c> command for this folder, with <c>--dir</c> only when it is not the default.</summary>
    public string Command(string rest) => Command(rest, Dir);

    /// <summary><see cref="Command(string)"/> for the folder <paramref name="dir"/>.</summary>
    public static string Command(string rest, string dir) => $"sudo orvano server {rest}{(dir == DefaultDir ? "" : $" --dir {dir}")}";

    public string EnvPath => Path.Combine(Dir, EnvFile);

    public string ComposePath => Path.Combine(Dir, ComposeFile);

    public string CaddyPath => Path.Combine(Dir, CaddyFile);

    /// <summary>The names <c>docker compose</c> looks for beside <c>compose.yaml</c>, in its order (spec 0102, AC-9).</summary>
    public static readonly IReadOnlyList<string> OverrideFiles =
        ["compose.override.yml", "compose.override.yaml", "docker-compose.override.yml", "docker-compose.override.yaml"];

    /// <summary>
    /// The owner's override file, the one <c>docker compose</c> itself would read in this folder, or
    /// <see langword="null"/>. Orvano reads it and never writes, copies or removes it.
    /// </summary>
    public string? OverridePath => OverrideFiles.Select(name => Path.Combine(Dir, name)).FirstOrDefault(File.Exists);

    public bool Exists => Directory.Exists(Dir);

    public bool HasEnv => File.Exists(EnvPath);

    /// <summary>Refuses the folder or any of its files when it is a link (AC-10).</summary>
    public void RefuseLinks()
    {
        if (IsLink(Dir))
        {
            throw CliErrors.InputInvalid($"--dir {Dir} is a link.", "Pass the real folder, not a link to it.");
        }

        foreach (var name in new[] { EnvFile, ComposeFile, CaddyFile, LockFile, UpgradeFiles.RecordFile, UpgradeFiles.ReleaseFile, UpgradeFiles.PreviousFolder, UpgradeFiles.StagingFolder })
        {
            var path = Path.Combine(Dir, name);
            if (IsLink(path))
            {
                throw CliErrors.InputInvalid($"{path} is a link.", "Replace it with the file itself, or remove it, then run the command again.");
            }
        }
    }

    // A link to a file or a folder, broken or not (readlink on the path itself).
    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    /// <summary>The folder when it exists, else its nearest existing parent (AC-7: what must be writable).</summary>
    public string NearestExisting()
    {
        var path = Path.GetFullPath(Dir);
        while (!Directory.Exists(path))
        {
            var parent = Path.GetDirectoryName(path);
            if (parent is null || parent == path)
            {
                return path;
            }

            path = parent;
        }

        return path;
    }

    /// <summary>Whether this user can create a file in the nearest existing folder; the probe file is deleted at once.</summary>
    public bool CanWrite()
    {
        try
        {
            var probe = Path.Combine(NearestExisting(), $".orvano-probe-{Guid.NewGuid():N}");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Creates the folder and sets it to <c>0700</c>, whatever the umask.</summary>
    public void EnsureFolder()
    {
        Directory.CreateDirectory(Dir);
        if (host.UnixModes && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Dir, FolderMode);
        }
    }

    /// <summary>The lock (AC-16): <c>.init.lock</c> held open with no sharing, or <c>cli.server_busy</c>.</summary>
    public IDisposable Lock()
    {
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (host.UnixModes && !OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = SecretMode;
            }

            return new FileStream(Path.Combine(Dir, LockFile), options);
        }
        catch (IOException e) when (HeldElsewhere(e))
        {
            throw CliErrors.ServerBusy(Dir);
        }
    }

    // An open refused because another handle holds the lock: on Unix .NET's flock fails with EWOULDBLOCK and the raw
    // errno becomes the HResult (11 on Linux, 35 on macOS); on Windows it is a sharing violation. Any other failure
    // (a full disk, an I/O error) is reported as itself, not as a busy folder.
    private static bool HeldElsewhere(IOException e) =>
        e.HResult == unchecked((int)0x80070020)
        || (OperatingSystem.IsLinux() && e.HResult == 11)
        || (OperatingSystem.IsMacOS() && e.HResult == 35);

    /// <summary>
    /// Whether the folder holds nothing but the lock and this command's own files of a run cut short (AC-10), so a
    /// fresh install may write it.
    /// </summary>
    /// <remarks>
    /// The backup folder <c>backups/</c> (spec 0092) counts as this command's own: it may hold another server's
    /// backups, copied in for a restore, which a fresh install leaves alone.
    /// </remarks>
    public bool HoldsOnlyOwnFiles() =>
        !Exists || Directory.EnumerateFileSystemEntries(Dir)
            .All(path => Path.GetFileName(path) is LockFile or ComposeFile or CaddyFile or UpgradeFiles.ReleaseFile || OwnTemp().IsMatch(Path.GetFileName(path))
                || (Path.GetFileName(path) == BackupsFolder && Directory.Exists(path) && !IsLink(path)));

    /// <summary>A file written whole or not at all: a new temporary file, its mode set explicitly, then a move.</summary>
    public void Write(string name, byte[] bytes, UnixFileMode mode)
    {
        var path = Path.Combine(Dir, name);
        if (IsLink(path))
        {
            throw CliErrors.InputInvalid($"{path} is a link.", "Replace it with the file itself, or remove it, then run the command again.");
        }

        var temp = Path.Combine(Dir, $"{name}.{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (host.UnixModes && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = mode & SecretMode;
        }

        try
        {
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            if (host.UnixModes && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, mode);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    /// <summary>Removes this command's temporary files left by a run cut short.</summary>
    public void RemoveOwnTemps()
    {
        if (!Exists)
        {
            return;
        }

        foreach (var entry in Directory.EnumerateFiles(Dir).Where(path => OwnTemp().IsMatch(Path.GetFileName(path))))
        {
            File.Delete(entry);
        }
    }
}

/// <summary>The files <c>orvano server init</c> writes, compiled into the binary (spec 0089, AC-10).</summary>
internal static class ServerAssets
{
    public static byte[] Compose => DevAssets.Compose;

    public static byte[] Caddyfile => Read("orvano.server.Caddyfile");

    public static byte[] EnvExample => Read("orvano.server.env.example");

    private static byte[] Read(string name)
    {
        using var stream = typeof(ServerAssets).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The CLI was built without its embedded {name}.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
