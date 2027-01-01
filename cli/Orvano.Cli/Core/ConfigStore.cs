using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Orvano.Cli.Core;

/// <summary>
/// <c>credentials.json</c> (spec 0031, "Files"): the saved CLI login per instance URL and the default URL. On Unix the
/// folder is made <c>0700</c> and each write goes to a temp file made <c>0600</c> at creation, then renamed over the
/// old file, so there is no moment with wider modes. A folder or file found with wider modes gets a warning. A change
/// reads the file again under a lock, so a login another terminal saved meanwhile stays.
/// </summary>
internal sealed class ConfigStore(CliHost host, Output output)
{
    public const string FileName = "credentials.json";

    /// <summary>The empty file a change holds open while it reads and writes.</summary>
    public const string LockFileName = FileName + ".lock";

    // A change takes milliseconds; past this something is stuck, and losing the new login would be worse than going on.
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);

    private const UnixFileMode OwnerOnlyFolder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode GroupOrOther = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private CredentialsFile? _loaded;

    /// <summary>The folder: <c>ORVANO_CONFIG_DIR</c>, else <c>%APPDATA%\orvano</c> on Windows, else <c>$XDG_CONFIG_HOME/orvano</c>, else <c>~/.config/orvano</c>.</summary>
    public string Folder
    {
        get
        {
            if (Value("ORVANO_CONFIG_DIR") is { } dir)
            {
                return Path.GetFullPath(dir, host.WorkingDirectory);
            }

            if (OperatingSystem.IsWindows() && Value("APPDATA") is { } appData)
            {
                return Path.Combine(appData, "orvano");
            }

            return Value("XDG_CONFIG_HOME") is { } xdg
                ? Path.Combine(xdg, "orvano")
                : Path.Combine(host.HomeDirectory, ".config", "orvano");
        }
    }

    public string FilePath => Path.Combine(Folder, FileName);

    /// <summary>The file, or an empty one when it does not exist yet. A broken file stops the run (<c>cli.config_invalid</c>).</summary>
    public CredentialsFile Load()
    {
        if (_loaded is not null)
        {
            return _loaded;
        }

        if (File.Exists(FilePath))
        {
            WarnIfOpen(Folder, isFolder: true);
            WarnIfOpen(FilePath, isFolder: false);
        }

        return _loaded = Read();
    }

    /// <summary>Changes the file as it is now, not as this run first read it: reads it again, applies <paramref name="change"/> and writes it.</summary>
    public void Update(Action<CredentialsFile> change)
    {
        MakeFolder();
        using var held = Lock();
        var file = Read();
        change(file);
        Save(file);
    }

    private CredentialsFile Read()
    {
        var path = FilePath;
        if (!File.Exists(path))
        {
            return new CredentialsFile();
        }

        CredentialsFile? file;
        try
        {
            file = JsonSerializer.Deserialize(File.ReadAllText(path), CliJsonContext.Default.CredentialsFile);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            throw CliErrors.ConfigInvalid(path, e is JsonException ? "it is not valid JSON." : e.Message);
        }

        // A login with no token, or null in its place, can only come from an edit by hand.
        if (file is null || file.Version != 1 || file.Instances is null || file.Instances.Values.Any(i => string.IsNullOrEmpty(i?.Token)))
        {
            throw CliErrors.ConfigInvalid(path, "it is not a version 1 credentials file.");
        }

        return file;
    }

    // Null when the lock stays taken past LockWait or the folder takes no lock file.
    private FileStream? Lock()
    {
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (host.UnixModes && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = OwnerOnlyFile;
        }

        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return new FileStream(Path.Combine(Folder, LockFileName), options);
            }
            catch (IOException) when (Stopwatch.GetElapsedTime(start) < LockWait)
            {
                Thread.Sleep(20);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>Writes the file: a temp file in the same folder, owner only from its creation, renamed over the old one.</summary>
    private void Save(CredentialsFile file)
    {
        var temp = Path.Combine(Folder, $"{FileName}.{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (host.UnixModes && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = OwnerOnlyFile;
        }

        try
        {
            using (var stream = new FileStream(temp, options))
            {
                JsonSerializer.Serialize(stream, file, Indented(CliJsonContext.Default.CredentialsFile));
                stream.WriteByte((byte)'\n');
            }

            File.Move(temp, FilePath, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }

        _loaded = file;
    }

    private void MakeFolder()
    {
        if (host.UnixModes && !OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(Folder, OwnerOnlyFolder);
        }
        else
        {
            Directory.CreateDirectory(Folder);
        }
    }

    /// <summary>The same type info, writing indented JSON (the files a person may read).</summary>
    public static JsonTypeInfo<T> Indented<T>(JsonTypeInfo<T> typeInfo) =>
        (JsonTypeInfo<T>)IndentedContext.GetTypeInfo(typeof(T))!;

    private static readonly CliJsonContext IndentedContext = new(new JsonSerializerOptions(CliJsonContext.Default.Options) { WriteIndented = true });

    private void WarnIfOpen(string path, bool isFolder)
    {
        if (!host.UnixModes || OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            if ((File.GetUnixFileMode(path) & GroupOrOther) != 0)
            {
                output.Notice($"Warning: {path} can be read by other users on this machine. Run chmod {(isFolder ? "700" : "600")} {path}.");
            }
        }
        catch (IOException)
        {
        }
    }

    private string? Value(string name) => host.GetEnvironment(name) is { Length: > 0 } value ? value : null;
}
