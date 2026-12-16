using System.Text.Json.Serialization;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The backup, project restore and instance restore events of spec 0092. No payload holds a path, a key, a bucket
// credential, a row, a file name or the output of pg_dump or pg_restore.

/// <summary>The payload of the <c>backup.requested</c>, <c>backup.started</c> and <c>backup.expired</c> events.</summary>
/// <param name="BackupId">The backup run.</param>
/// <param name="Kind"><c>nightly</c>, <c>manual</c>, <c>pre_restore</c>, <c>pre_upgrade</c> or <c>project</c>.</param>
/// <param name="Target">Where it is written: <c>local</c> or <c>s3</c>.</param>
/// <param name="ProjectId">The project of a <c>project</c> backup or a project's safety backup; left out for an instance backup.</param>
public sealed record BackupChanged(BackupId BackupId, string Kind, string Target,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProjectId? ProjectId = null)
{
    /// <summary>The type of a backup someone asked for.</summary>
    public const string RequestedType = "backup.requested";

    /// <summary>The type of a backup that began.</summary>
    public const string StartedType = "backup.started";

    /// <summary>The type of a backup the retention deleted.</summary>
    public const string ExpiredType = "backup.expired";

    /// <summary><c>backup.requested</c>, registered by the Backups module.</summary>
    public static EventDefinition<BackupChanged> Requested { get; } = new(
        RequestedType,
        "A backup was requested",
        "Sent when an admin, a developer, an agent or the server's CLI asks for a backup of the instance or of one project's database. The backup itself starts soon after.",
        OrvanoJsonContext.Default.BackupChanged);

    /// <summary><c>backup.started</c>, registered by the Backups module.</summary>
    public static EventDefinition<BackupChanged> Started { get; } = new(
        StartedType,
        "A backup started",
        "Sent when a nightly, manual, safety or project backup begins writing to its target.",
        OrvanoJsonContext.Default.BackupChanged);

    /// <summary><c>backup.expired</c>, registered by the Backups module.</summary>
    public static EventDefinition<BackupChanged> Expired { get; } = new(
        ExpiredType,
        "A backup expired",
        "Sent when the retention deletes a backup older than the instance's retention days, files first and then its record.",
        OrvanoJsonContext.Default.BackupChanged);
}

/// <summary>The payload of the <c>backup.succeeded</c> event.</summary>
/// <param name="BackupId">The backup run.</param>
/// <param name="Kind"><c>nightly</c>, <c>manual</c>, <c>pre_restore</c>, <c>pre_upgrade</c> or <c>project</c>.</param>
/// <param name="Target"><c>local</c> or <c>s3</c>.</param>
/// <param name="TotalBytes">The size of every file it wrote, encrypted.</param>
/// <param name="DatabaseBytes">The size of its database file.</param>
/// <param name="FilesBytes">The size of its file archives.</param>
/// <param name="DurationMs">How long it ran.</param>
/// <param name="ProjectId">The project of a project backup; left out for an instance backup.</param>
public sealed record BackupSucceeded(BackupId BackupId, string Kind, string Target, long TotalBytes, long DatabaseBytes, long FilesBytes, long DurationMs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProjectId? ProjectId = null)
{
    /// <summary>The event type.</summary>
    public const string Type = "backup.succeeded";

    /// <summary>The definition, registered by the Backups module.</summary>
    public static EventDefinition<BackupSucceeded> Definition { get; } = new(
        Type,
        "A backup finished",
        "Sent when a backup's files and its manifest are written, encrypted, to its target. It is usable from now until it expires.",
        OrvanoJsonContext.Default.BackupSucceeded);
}

/// <summary>The payload of the <c>backup.failed</c> event.</summary>
/// <param name="BackupId">The backup run.</param>
/// <param name="Kind"><c>nightly</c>, <c>manual</c>, <c>pre_restore</c>, <c>pre_upgrade</c> or <c>project</c>.</param>
/// <param name="Target"><c>local</c> or <c>s3</c>.</param>
/// <param name="FailureReason">A stable code: <c>timeout</c>, <c>interrupted</c>, <c>dump_failed</c>, <c>target_unavailable</c>, <c>target_unwritable</c>, <c>fence_busy</c>, <c>out_of_space</c> or <c>internal</c>.</param>
/// <param name="ProjectId">The project of a project backup; left out for an instance backup.</param>
public sealed record BackupFailed(BackupId BackupId, string Kind, string Target, string FailureReason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProjectId? ProjectId = null)
{
    /// <summary>The event type.</summary>
    public const string Type = "backup.failed";

    /// <summary>The definition, registered by the Backups module.</summary>
    public static EventDefinition<BackupFailed> Definition { get; } = new(
        Type,
        "A backup failed",
        "Sent when a backup stops before its manifest is written. What it wrote is deleted; failure_reason says why.",
        OrvanoJsonContext.Default.BackupFailed);
}

/// <summary>The payload of the <c>db_restore.requested</c> and <c>db_restore.started</c> events.</summary>
/// <param name="RestoreId">The restore.</param>
/// <param name="BackupId">The backup it restores from.</param>
public sealed record DbRestoreChanged(RestoreId RestoreId, BackupId BackupId)
{
    /// <summary>The type of a restore an admin asked for.</summary>
    public const string RequestedType = "db_restore.requested";

    /// <summary>The type of a restore that began.</summary>
    public const string StartedType = "db_restore.started";

    /// <summary><c>db_restore.requested</c>, registered by the Backups module.</summary>
    public static EventDefinition<DbRestoreChanged> Requested { get; } = new(
        RequestedType,
        "A database restore was requested",
        "Sent when an admin asks to replace the rows of every table of the project with those of a backup.",
        OrvanoJsonContext.Default.DbRestoreChanged);

    /// <summary><c>db_restore.started</c>, registered by the Backups module.</summary>
    public static EventDefinition<DbRestoreChanged> Started { get; } = new(
        StartedType,
        "A database restore started",
        "Sent when a project's restore begins: a safety backup of the current rows comes first.",
        OrvanoJsonContext.Default.DbRestoreChanged);
}

/// <summary>The payload of the <c>db_restore.succeeded</c> event.</summary>
/// <param name="RestoreId">The restore.</param>
/// <param name="BackupId">The backup it restored from.</param>
/// <param name="SafetyBackupId">The backup of the rows it replaced.</param>
/// <param name="Tables">How many tables it loaded.</param>
/// <param name="Rows">How many rows it loaded.</param>
public sealed record DbRestoreSucceeded(RestoreId RestoreId, BackupId BackupId, BackupId SafetyBackupId, int Tables, long Rows)
{
    /// <summary>The event type.</summary>
    public const string Type = "db_restore.succeeded";

    /// <summary>The definition, registered by the Backups module.</summary>
    public static EventDefinition<DbRestoreSucceeded> Definition { get; } = new(
        Type,
        "A database restore finished",
        "Sent when the rows of every table of the project were replaced with those of a backup, in one transaction. No row event is sent for the rows it changed, so read the tables again.",
        OrvanoJsonContext.Default.DbRestoreSucceeded);
}

/// <summary>The payload of the <c>db_restore.failed</c> event.</summary>
/// <param name="RestoreId">The restore.</param>
/// <param name="BackupId">The backup it was restoring from, or <see langword="null"/> when that backup was deleted.</param>
/// <param name="FailureReason">A stable code: <c>schema_changed</c>, <c>privileges</c>, <c>safety_backup_failed</c>, <c>download_failed</c>, <c>key_missing</c>, <c>out_of_space</c>, <c>load_failed</c>, <c>timeout</c> or <c>internal</c>.</param>
public sealed record DbRestoreFailed(RestoreId RestoreId, BackupId? BackupId, string FailureReason)
{
    /// <summary>The event type.</summary>
    public const string Type = "db_restore.failed";

    /// <summary>The definition, registered by the Backups module.</summary>
    public static EventDefinition<DbRestoreFailed> Definition { get; } = new(
        Type,
        "A database restore failed",
        "Sent when a project's restore stops. Its rows are as they were before it; failure_reason says why.",
        OrvanoJsonContext.Default.DbRestoreFailed);
}

/// <summary>The payload of the <c>instance.restored</c> event.</summary>
/// <param name="BackupId">The backup the instance was restored from.</param>
/// <param name="SafetyBackupId">The backup taken of what the restore replaced, or <see langword="null"/> on a fresh server.</param>
/// <param name="BackupVersion">The Orvano version that made the backup.</param>
/// <param name="OrvanoVersion">The Orvano version that restored it.</param>
public sealed record InstanceRestored(BackupId BackupId, BackupId? SafetyBackupId, string BackupVersion, string OrvanoVersion)
{
    /// <summary>The event type.</summary>
    public const string Type = "instance.restored";

    /// <summary>The definition, registered by the Backups module.</summary>
    public static EventDefinition<InstanceRestored> Definition { get; } = new(
        Type,
        "The instance was restored from a backup",
        "Sent once when the server's CLI restored the whole instance, database and files, from a backup. Events and jobs pending at the backup's moment run once more.",
        OrvanoJsonContext.Default.InstanceRestored);
}

/// <summary>The payload of the <c>instance.upgraded</c> event (spec 0095, AC-8).</summary>
/// <param name="FromVersion">The Orvano version the server ran before the upgrade.</param>
/// <param name="ToVersion">The Orvano version that migrated the database.</param>
/// <param name="BackupId">The <c>pre_upgrade</c> backup taken just before.</param>
/// <param name="MigrationsApplied">How many platform migrations this run applied.</param>
public sealed record InstanceUpgraded(string FromVersion, string ToVersion, BackupId BackupId, int MigrationsApplied)
{
    /// <summary>The event type.</summary>
    public const string Type = "instance.upgraded";

    /// <summary>The definition, registered by the Backups module.</summary>
    public static EventDefinition<InstanceUpgraded> Definition { get; } = new(
        Type,
        "The instance was upgraded to a new Orvano version",
        "Sent when the server's CLI upgraded Orvano: a pre_upgrade backup was taken, then the new version migrated the platform database. A rollback restores that backup, so this event is gone afterwards.",
        OrvanoJsonContext.Default.InstanceUpgraded);
}
