using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Dev;

/// <summary>
/// One local stack's names and its state folder, <c>&lt;config folder&gt;/dev/&lt;name&gt;/</c> (spec 0059): the
/// embedded Compose files, <c>.env</c> and <c>state.json</c> (owner only), and the lock that keeps two commands apart.
/// </summary>
internal sealed partial class DevStack
{
    public const string DefaultName = "default";
    public const int DefaultPort = 7480;
    public const string DefaultEmail = "admin@orvano.localhost";
    public const string DefaultProjectName = "local";
    public const string TagFromCli = "cli";
    public const string TagFromFlag = "flag";

    public const string ComposeFile = "compose.yaml";
    public const string DevComposeFile = "compose.dev.yaml";
    public const string CaddyFile = "dev.Caddyfile";
    public const string EnvFile = ".env";
    public const string StateFile = "state.json";
    public const string LockFile = "lock";

    /// <summary>The setup token alphabet (Crockford base32, spec 0010).</summary>
    public const string SetupTokenAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>The admin password alphabet: lowercase Crockford base32, five bits a character (AC-5).</summary>
    public const string PasswordAlphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    public const int PasswordLength = 24;

    /// <summary>The executor subnet pools a dev stack may take, <c>10.214.0.0/16</c> to <c>10.245.0.0/16</c> (AC-11).</summary>
    public static readonly IReadOnlyList<string> SandboxPools = [.. Enumerable.Range(214, 32).Select(i => $"10.{i}.0.0/16")];

    private const UnixFileMode OwnerOnlyFolder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly JsonSerializerOptions IndentedOptions = new(DevJsonContext.Default.Options) { WriteIndented = true };
    private static readonly DevJsonContext Indented = new(IndentedOptions);

    private readonly CliHost _host;

    public DevStack(CliHost host, string configFolder, string name)
    {
        _host = host;
        Name = name;
        DevFolder = Path.Combine(configFolder, "dev");
        Folder = Path.Combine(DevFolder, name);
    }

    public string Name { get; }

    /// <summary>The Compose project, <c>orvano-dev-&lt;name&gt;</c>.</summary>
    public string Project => $"orvano-dev-{Name}";

    /// <summary>The executor's instance, <c>dev&lt;name&gt;</c> (at most 16 characters).</summary>
    public string Instance => $"dev{Name}";

    public string DevFolder { get; }

    public string Folder { get; }

    public string EnvPath => Path.Combine(Folder, EnvFile);

    public string StatePath => Path.Combine(Folder, StateFile);

    public static string UrlFor(int port) => $"http://localhost:{port.ToString(CultureInfo.InvariantCulture)}";

    [GeneratedRegex("^[a-z][a-z0-9]{0,12}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NameRule();

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TagRule();

    public static bool IsName(string name) => NameRule().IsMatch(name);

    /// <summary>An image tag as Docker names it: a leading <c>v</c> before a digit is dropped (images are <c>X.Y.Z</c>).</summary>
    public static string? NormalizeTag(string tag)
    {
        var trimmed = tag.Trim();
        if (trimmed.Length > 1 && trimmed[0] == 'v' && char.IsAsciiDigit(trimmed[1]))
        {
            trimmed = trimmed[1..];
        }

        return TagRule().IsMatch(trimmed) ? trimmed : null;
    }

    // ---- Files --------------------------------------------------------------------------------------------------

    public bool Exists => Directory.Exists(Folder);

    /// <summary>The stored state, or <see langword="null"/> when there is none or it cannot be read.</summary>
    public DevState? ReadState() => ReadState(StatePath);

    private static DevState? ReadState(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var state = JsonSerializer.Deserialize(File.ReadAllText(path), DevJsonContext.Default.DevState);
            return state is { Version: 1 } && state.Admin is { Email.Length: > 0, Password.Length: > 0 } ? state : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void WriteState(DevState state) =>
        WriteOwnerOnly(StatePath, JsonSerializer.SerializeToUtf8Bytes(state, Indented.DevState).Concat("\n"u8.ToArray()).ToArray());

    /// <summary>Writes the three embedded files, so they always match this binary (AC-13).</summary>
    public void WriteAssets()
    {
        WriteOwnerOnly(Path.Combine(Folder, ComposeFile), DevAssets.Compose);
        WriteOwnerOnly(Path.Combine(Folder, DevComposeFile), DevAssets.DevCompose);
        WriteOwnerOnly(Path.Combine(Folder, CaddyFile), DevAssets.Caddyfile);
    }

    public bool HasAssets =>
        File.Exists(Path.Combine(Folder, ComposeFile)) && File.Exists(Path.Combine(Folder, DevComposeFile)) && File.Exists(Path.Combine(Folder, CaddyFile));

    /// <summary>The <c>.env</c> lines as name and value, in file order; <see langword="null"/> when there is none.</summary>
    public List<KeyValuePair<string, string>>? ReadEnv()
    {
        if (!File.Exists(EnvPath))
        {
            return null;
        }

        var values = new List<KeyValuePair<string, string>>();
        foreach (var line in File.ReadAllLines(EnvPath))
        {
            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (line.StartsWith('#') || equals <= 0)
            {
                continue;
            }

            values.Add(new(line[..equals].Trim(), line[(equals + 1)..].Trim()));
        }

        return values;
    }

    public void WriteEnv(IEnumerable<KeyValuePair<string, string>> values)
    {
        var text = new StringBuilder("# Written by orvano dev (spec 0059). It holds this local stack's secrets: keep it owner only.\n");
        foreach (var (name, value) in values)
        {
            text.Append(name).Append('=').Append(value).Append('\n');
        }

        WriteOwnerOnly(EnvPath, Encoding.UTF8.GetBytes(text.ToString()));
    }

    /// <summary>Deletes the state folder and everything in it.</summary>
    public void Delete()
    {
        if (Directory.Exists(Folder))
        {
            Directory.Delete(Folder, recursive: true);
        }
    }

    /// <summary>
    /// Takes the stack's lock: the <c>lock</c> file held open with no sharing (an exclusive <c>flock</c> on Unix), or
    /// <c>cli.dev_busy</c> while another command holds it.
    /// </summary>
    public IDisposable Lock()
    {
        var made = !Directory.Exists(Folder);
        EnsureFolder();
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (_host.UnixModes && !OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = OwnerOnlyFile;
            }

            return new Held(new FileStream(Path.Combine(Folder, LockFile), options), made ? Folder : null);
        }
        catch (IOException)
        {
            throw CliErrors.DevBusy(Name);
        }
    }

    // The lock; a folder the lock alone made (a stop of a stack never made) goes again when it is released.
    private sealed class Held(FileStream stream, string? madeFolder) : IDisposable
    {
        public void Dispose()
        {
            stream.Dispose();
            if (madeFolder is not null && Directory.Exists(madeFolder)
                && Directory.EnumerateFileSystemEntries(madeFolder).All(entry => Path.GetFileName(entry) == LockFile))
            {
                Directory.Delete(madeFolder, recursive: true);
            }
        }
    }

    public void EnsureFolder()
    {
        if (_host.UnixModes && !OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(DevFolder, OwnerOnlyFolder);
            Directory.CreateDirectory(Folder, OwnerOnlyFolder);
            File.SetUnixFileMode(Folder, OwnerOnlyFolder);
        }
        else
        {
            Directory.CreateDirectory(Folder);
        }
    }

    // A temp file in the same folder, owner only from its creation, renamed over the old one.
    private void WriteOwnerOnly(string path, byte[] bytes)
    {
        EnsureFolder();
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (_host.UnixModes && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = OwnerOnlyFile;
        }

        try
        {
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(bytes);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    // ---- The sandbox pool (AC-11) -------------------------------------------------------------------------------

    /// <summary>The first pool no other dev stack's <c>state.json</c> holds; all taken is <c>cli.usage</c>.</summary>
    public string FreeSandboxPool()
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        if (Directory.Exists(DevFolder))
        {
            foreach (var folder in Directory.EnumerateDirectories(DevFolder))
            {
                if (Path.GetFileName(folder) != Name && ReadState(Path.Combine(folder, StateFile)) is { SandboxPool.Length: > 0 } other)
                {
                    taken.Add(other.SandboxPool);
                }
            }
        }

        return SandboxPools.FirstOrDefault(pool => !taken.Contains(pool))
            ?? throw CliErrors.Usage($"All {SandboxPools.Count} local stack subnet pools are taken by other local stacks.", "Remove one you no longer need with orvano dev reset --name <name>.");
    }

    // ---- Secrets (AC-4, AC-5) -----------------------------------------------------------------------------------

    /// <summary>Characters picked from <paramref name="alphabet"/> with <see cref="RandomNumberGenerator.GetInt32(int)"/>, so no bias.</summary>
    public static string RandomText(string alphabet, int length)
    {
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }

        return new string(chars);
    }

    /// <summary>The four secrets of a new stack's <c>.env</c>, fresh from <see cref="RandomNumberGenerator"/>.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> NewSecrets() =>
    [
        new("POSTGRES_PASSWORD", Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))),
        new("ORVANO_MASTER_KEY", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
        new("ORVANO_EXECUTOR_TOKEN", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
        new("ORVANO_SETUP_TOKEN", RandomText(SetupTokenAlphabet, 32)),
    ];

    public static readonly IReadOnlyList<string> SecretNames = ["POSTGRES_PASSWORD", "ORVANO_MASTER_KEY", "ORVANO_EXECUTOR_TOKEN", "ORVANO_SETUP_TOKEN"];
}

/// <summary>The Compose files compiled into the binary (AC-13).</summary>
internal static class DevAssets
{
    public static byte[] Compose => Read("orvano.dev.compose.yaml");

    public static byte[] DevCompose => Read("orvano.dev.compose.dev.yaml");

    public static byte[] Caddyfile => Read("orvano.dev.Caddyfile");

    private static byte[] Read(string name)
    {
        using var stream = typeof(DevAssets).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The CLI was built without its embedded {name}.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
