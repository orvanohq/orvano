using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orvano.Cli.Core;
using Orvano.Wire.Versions;

namespace Orvano.Cli.Commands.Server;

/// <summary>An upgrade's stages, in order (spec 0095, AC-14).</summary>
internal static class UpgradeStages
{
    public const string Checked = "checked";
    public const string Stopped = "stopped";
    public const string BackedUp = "backed_up";
    public const string Swapped = "swapped";
    public const string Migrated = "migrated";
    public const string Started = "started";
    public const string RollingBack = "rolling_back";
    public const string Restored = "restored";

    private static readonly string[] Order = [Checked, Stopped, BackedUp, Swapped, Migrated, Started];

    /// <summary>Whether <paramref name="stage"/> is <paramref name="at"/> or later on the way forward.</summary>
    public static bool AtLeast(string? stage, string at) => Array.IndexOf(Order, stage) >= Array.IndexOf(Order, at) && Array.IndexOf(Order, at) >= 0;
}

/// <summary>An upgrade's statuses (spec 0095, AC-14).</summary>
internal static class UpgradeStatuses
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string StartFailed = "start_failed";
    public const string Failed = "failed";
    public const string RolledBack = "rolled_back";
}

/// <summary><c>upgrade.json</c> (spec 0095, AC-14): the last upgrade, with no secret.</summary>
internal sealed record UpgradeRecord(
    int Format,
    string FromVersion,
    string ToVersion,
    string? BackupId,
    string? BackupExpiresAt,
    string Stage,
    string Status,
    string? FailureReason,
    string StartedAt,
    string? FinishedAt,
    string? RolledBackAt);

/// <summary><c>.orvano-release.json</c> (spec 0095, AC-15): the version and the hashes of the files as written.</summary>
internal sealed record ServerRelease(string Version, string ComposeSha256, string CaddyfileSha256);

/// <summary>The upgrade's files in the server folder (spec 0095, AC-12, AC-14, AC-15).</summary>
internal static partial class UpgradeFiles
{
    public const string RecordFile = "upgrade.json";
    public const string ReleaseFile = ".orvano-release.json";
    public const string PreviousFolder = "previous";
    public const string StagingFolder = ".upgrade";
    public const string StagedEnvFile = "upgrade.env";

    /// <summary>How many <c>previous/&lt;version&gt;/</c> folders an upgrade keeps.</summary>
    public const int KeepPrevious = 3;

    // ---- upgrade.json ----------------------------------------------------------------------------------------------

    public static UpgradeRecord? ReadRecord(ServerFolder folder)
    {
        var path = Path.Combine(folder.Dir, RecordFile);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var record = JsonSerializer.Deserialize(File.ReadAllText(path), ServerJsonContext.Default.UpgradeRecord);
            return record is { Format: 1 } && ReleaseVersion.TryParse(record.FromVersion) is not null && ReleaseVersion.TryParse(record.ToVersion) is not null
                ? record
                : throw RecordUnreadable(path);
        }
        catch (JsonException)
        {
            throw RecordUnreadable(path);
        }
    }

    private static CliException RecordUnreadable(string path) =>
        CliErrors.InputInvalid($"{path} is not an upgrade record this CLI can read.", "Move it aside (it holds only the last upgrade's history), then run the command again.");

    public static void WriteRecord(ServerFolder folder, UpgradeRecord record) =>
        folder.Write(RecordFile, JsonSerializer.SerializeToUtf8Bytes(record, ServerJsonContext.Default.UpgradeRecord), ServerFolder.SecretMode);

    // ---- .orvano-release.json ----------------------------------------------------------------------------------------

    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static ServerRelease? ReadRelease(ServerFolder folder)
    {
        var path = Path.Combine(folder.Dir, ReleaseFile);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), ServerJsonContext.Default.ServerRelease) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Records the version and the hashes of <c>compose.yaml</c> and <c>Caddyfile</c> as they are now.</summary>
    /// <param name="folder">The server folder.</param>
    /// <param name="version">The version the files are from.</param>
    /// <param name="written">
    /// The files just written, or null for both. Another file keeps the hash on record, so a change of the owner's stays one.
    /// </param>
    public static void WriteRelease(ServerFolder folder, string version, IReadOnlyCollection<string>? written = null)
    {
        var known = written is null ? null : ReadRelease(folder);
        string Hash(string name, string? recorded) =>
            recorded is null || written!.Contains(name) ? Sha256(File.ReadAllBytes(Path.Combine(folder.Dir, name))) : recorded;
        var release = new ServerRelease(version, Hash(ServerFolder.ComposeFile, known?.ComposeSha256), Hash(ServerFolder.CaddyFile, known?.CaddyfileSha256));
        folder.Write(ReleaseFile, JsonSerializer.SerializeToUtf8Bytes(release, ServerJsonContext.Default.ServerRelease), ServerFolder.SharedMode);
    }

    /// <summary>The files whose hash differs from the record; none without a record (a folder from before spec 0095).</summary>
    public static IReadOnlyList<string> LocalChanges(ServerFolder folder)
    {
        if (ReadRelease(folder) is not { } release)
        {
            return [];
        }

        var changed = new List<string>();
        if (!File.Exists(folder.ComposePath) || Sha256(File.ReadAllBytes(folder.ComposePath)) != release.ComposeSha256)
        {
            changed.Add(ServerFolder.ComposeFile);
        }

        if (!File.Exists(folder.CaddyPath) || Sha256(File.ReadAllBytes(folder.CaddyPath)) != release.CaddyfileSha256)
        {
            changed.Add(ServerFolder.CaddyFile);
        }

        return changed;
    }

    /// <summary>
    /// The files that already are this CLI's own though the release record still names the old ones: a swap of AC-12 cut off
    /// before it was recorded. Each has its old bytes in <c>previous/&lt;from&gt;/</c>, which the swap copies there first.
    /// </summary>
    public static IReadOnlyList<string> HalfSwapped(ServerFolder folder, string from)
    {
        var release = ReadRelease(folder);
        var half = new List<string>();
        foreach (var (name, own, recorded) in new[]
        {
            (ServerFolder.ComposeFile, ServerAssets.Compose, release?.ComposeSha256), (ServerFolder.CaddyFile, ServerAssets.Caddyfile, release?.CaddyfileSha256),
        })
        {
            var path = Path.Combine(folder.Dir, name);
            var old = Path.Combine(PreviousDir(folder, from), name);
            if (File.Exists(path) && File.Exists(old) && Sha256(own) is var hash && hash != recorded
                && Sha256(File.ReadAllBytes(path)) == hash && Sha256(File.ReadAllBytes(old)) != hash)
            {
                half.Add(name);
            }
        }

        return half;
    }

    // ---- previous/<version>/ -------------------------------------------------------------------------------------

    public static string PreviousDir(ServerFolder folder, string version) => Path.Combine(folder.Dir, PreviousFolder, version);

    /// <summary>Copies <c>compose.yaml</c> and <c>Caddyfile</c> to <c>previous/&lt;version&gt;/</c> and keeps the three newest.</summary>
    public static void SavePrevious(ServerFolder folder, string version)
    {
        var parent = new ServerFolder(folder.Host, Path.Combine(folder.Dir, PreviousFolder));
        parent.EnsureFolder();
        var target = new ServerFolder(folder.Host, PreviousDir(folder, version));
        target.EnsureFolder();
        target.Write(ServerFolder.ComposeFile, File.ReadAllBytes(folder.ComposePath), ServerFolder.SharedMode);
        target.Write(ServerFolder.CaddyFile, File.ReadAllBytes(folder.CaddyPath), ServerFolder.SharedMode);
        var versions = Directory.EnumerateDirectories(parent.Dir)
            .Select(path => (Path: path, Version: ReleaseVersion.TryParse(Path.GetFileName(path))))
            .Where(entry => entry.Version is not null && new FileInfo(entry.Path).LinkTarget is null)
            .OrderByDescending(entry => entry.Version)
            .ToList();
        // The folder just written is always kept, whatever its version: a rollback needs it.
        foreach (var old in versions.Where(entry => !string.Equals(Path.GetFileName(entry.Path), version, StringComparison.Ordinal)).Skip(KeepPrevious - 1))
        {
            Directory.Delete(old.Path, recursive: true);
        }
    }

    /// <summary>Whether <c>previous/&lt;version&gt;/</c> holds both files.</summary>
    public static bool HasPrevious(ServerFolder folder, string version) =>
        File.Exists(Path.Combine(PreviousDir(folder, version), ServerFolder.ComposeFile)) && File.Exists(Path.Combine(PreviousDir(folder, version), ServerFolder.CaddyFile));

    /// <summary>Copies the files in <c>previous/&lt;version&gt;/</c> back into the folder, or only <paramref name="names"/>.</summary>
    public static void RestorePrevious(ServerFolder folder, string version, IReadOnlyList<string>? names = null)
    {
        foreach (var name in names ?? [ServerFolder.ComposeFile, ServerFolder.CaddyFile])
        {
            folder.Write(name, File.ReadAllBytes(Path.Combine(PreviousDir(folder, version), name)), ServerFolder.SharedMode);
        }
    }

    // ---- .env ------------------------------------------------------------------------------------------------------

    [GeneratedRegex(@"^\s*(?:#\s*)?(?:export\s+)?(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=", RegexOptions.CultureInvariant)]
    private static partial Regex AnySetting();

    [GeneratedRegex(@"^(?<name>[A-Z][A-Z0-9_]*)=(?<value>.*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex SetLine();

    /// <summary>Every name a line of <paramref name="env"/> sets, commented out or not (AC-12).</summary>
    public static HashSet<string> Present(string env) =>
        [.. Lines(env).Select(line => AnySetting().Match(line)).Where(m => m.Success).Select(m => m.Groups["name"].Value)];

    /// <summary>
    /// The settings the template sets uncommented that <paramref name="env"/> lacks, in the template's order: the
    /// example value, or a new secret for a name <c>server init</c> generates (AC-12).
    /// </summary>
    public static IReadOnlyList<(string Name, string Value)> Additions(string template, string env)
    {
        var present = Present(env);
        var secrets = ServerEnv.NewSecrets();
        var added = new List<(string, string)>();
        foreach (var line in Lines(template))
        {
            if (SetLine().Match(line) is { Success: true } match && match.Groups["name"].Value is var name && name != ServerEnv.Version && present.Add(name))
            {
                added.Add((name, secrets.TryGetValue(name, out var secret) ? secret : match.Groups["value"].Value));
            }
        }

        return added;
    }

    /// <summary>
    /// <c>.env</c> with <c>ORVANO_VERSION</c> set to <paramref name="version"/> on every line that sets it, and the
    /// additions appended under one comment line; <c>\n</c> line ends, ending in a newline.
    /// </summary>
    public static string Rewrite(string env, string version, IReadOnlyList<(string Name, string Value)> additions, string? comment)
    {
        var text = new StringBuilder();
        var set = false;
        foreach (var line in Lines(env))
        {
            // However the line is written: Compose takes the last one, so one left alone would win over the new pin.
            if (ServerEnv.Setting(line) is { Name: ServerEnv.Version })
            {
                text.Append(ServerEnv.Version).Append('=').Append(version).Append('\n');
                set = true;
            }
            else
            {
                text.Append(line).Append('\n');
            }
        }

        var body = text.ToString().TrimEnd('\n') + "\n";
        if (!set)
        {
            body += $"{ServerEnv.Version}={version}\n";
        }

        if (additions.Count > 0)
        {
            body += $"\n# {comment}\n" + string.Concat(additions.Select(a => $"{a.Name}={a.Value}\n"));
        }

        return body;
    }

    /// <summary>The staged <c>upgrade.env</c>: the new pin and the added settings, which Compose reads after <c>.env</c>.</summary>
    public static string StagedEnv(string version, IReadOnlyList<(string Name, string Value)> additions) =>
        $"{ServerEnv.Version}={version}\n" + string.Concat(additions.Select(a => $"{a.Name}={a.Value}\n"));

    private static string[] Lines(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        return text.EndsWith('\n') ? lines[..^1] : lines;
    }
}
