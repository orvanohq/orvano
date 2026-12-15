using Orvano.Wire.Errors;

namespace Orvano.Modules.Backups;

/// <summary>The backup endpoints' own codes (spec 0092).</summary>
internal static class BackupsErrors
{
    private const string Docs = "/docs/operate/backups/";

    public static readonly ErrorDefinition NotFound = new("backup.not_found", 404, "No such backup",
        "There is no usable backup with this ID here: it never existed, it failed, it expired, or it does not hold this project.",
        "List the backups and pick one that succeeded and has not expired.",
        Docs);

    public static readonly ErrorDefinition InProgress = new("backup.in_progress", 409, "A backup or restore is already running",
        "Only one backup or restore runs on an instance at a time, and a request never waits behind another.",
        "Wait until the running backup or restore ends, then ask again.",
        Docs);

    public static readonly ErrorDefinition Disabled = new("backup.disabled", 409, "Backups are turned off",
        "The operator turned backups off (Backups:Enabled), so no backup can be made on this instance.",
        "Ask the operator to set ORVANO_BACKUPS_ENABLED to true.",
        Docs);

    public static readonly ErrorDefinition KeyMissing = new("backup.key_missing", 409, "The backup's key is not configured",
        "The backup was encrypted under a master key this server no longer has, so it cannot be opened.",
        "Add that master key to ORVANO_PREVIOUS_MASTER_KEYS and restart, or pick a newer backup.",
        Docs);

    public static readonly ErrorDefinition SchemaChanged = new("db_backup.schema_changed", 409, "The tables changed since that backup",
        "A project's rows restore only into tables shaped exactly as they were in the backup, and some table, column or constraint was added, dropped or changed since.",
        "Apply or revert migrations until the tables match that backup, or restore the whole instance.",
        Docs);

    public static readonly ErrorDefinition RestoreNotFound = new("db_restore.not_found", 404, "No such restore",
        "The project has no database restore with this ID.",
        "Use the ID the restore request answered.",
        Docs);

    public static IReadOnlyList<ErrorDefinition> All { get; } = [NotFound, InProgress, Disabled, KeyMissing, SchemaChanged, RestoreNotFound];
}
