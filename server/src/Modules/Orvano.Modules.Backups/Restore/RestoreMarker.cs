using System.Text.Json;
using Orvano.Modules.Backups.Jobs;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Backups.Restore;

/// <summary>
/// <c>&lt;LocalPath&gt;/tmp/restore-in-progress.json</c> (spec 0092, AC-15 step 0): written before a restore changes
/// anything and deleted at its end. While it exists, <c>orvano</c> refuses to start. <see cref="DatabaseChanging"/> is set
/// only after the safety step ended, right before the database is dropped: a restore run again skips the safety backup
/// only then, and takes it again when the first run stopped before (a <see langword="null"/> <see cref="SafetyBackupId"/>
/// alone cannot say which, since an unclaimed server takes none).
/// </summary>
internal sealed record RestoreMarker(BackupId BackupId, DateTimeOffset StartedAt, BackupId? SafetyBackupId, bool DatabaseChanging)
{
    public const string FileName = "restore-in-progress.json";

    /// <summary>The line <c>orvano</c> prints when it refuses to start.</summary>
    public const string StartRefusal = "A restore did not finish: run orvano server restore again";

    public static string PathIn(string workPath) => Path.Combine(workPath, FileName);

    public static RestoreMarker? Read(string workPath)
    {
        var path = PathIn(workPath);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(File.ReadAllBytes(path), BackupsJsonContext.Default.RestoreMarker);
        }
        catch (JsonException)
        {
            // An unreadable marker still marks an unfinished restore; only its details are lost. The database may have
            // been dropped already, so it counts as changing.
            return new RestoreMarker(default, DateTimeOffset.MinValue, null, DatabaseChanging: true);
        }
    }

    public void Write(string workPath)
    {
        Directory.CreateDirectory(workPath);
        var path = PathIn(workPath);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(this, BackupsJsonContext.Default.RestoreMarker));
        File.Move(temporary, path, overwrite: true);
    }

    public static bool Delete(string workPath)
    {
        var path = PathIn(workPath);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }
}
