using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orvano.Cli.Commands.Server;

// ---- What the setup sends and reads (the contract; only the fields the CLI uses) -----------------------------------

internal sealed record ServerSetupStatus(bool Claimed);

internal sealed record ServerClaimRequest(string SetupToken, string Email, string Name, string Password, string OrganizationName);

internal sealed record ServerSessionBody(string? Role, string Access, string? CsrfToken);

internal sealed record ServerSmtpRequest(
    string Host,
    int Port,
    string Security,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Username,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Password,
    string FromAddress,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FromName);

internal sealed record ServerTestEmailRequest(string To);

// ---- What orvano server init prints with --json (AC-15, AC-17) -----------------------------------------------------

internal sealed record ServerInitResult(
    string Dir,
    string Domain,
    string? ConsoleDomain,
    string Url,
    string Version,
    bool Claimed,
    bool AlreadyClaimed,
    string Smtp,
    string Https,
    IReadOnlyList<string> Warnings);

internal sealed record ServerPlanFile(string Path, string Mode, string Action);

internal sealed record ServerPlanResult(
    bool DryRun,
    string Dir,
    string? Domain,
    string? ConsoleDomain,
    string Version,
    IReadOnlyList<ServerPlanFile> Files,
    IReadOnlyList<string> Generated,
    IReadOnlyList<string> Commands,
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Warnings);

// ---- What the backup commands inside the orvano image print, one JSON object a line (spec 0092, AC-14) -----------

/// <summary>One line: a progress <c>stage</c>, the final <c>result</c>, or the final <c>error</c>.</summary>
internal sealed record BackupLine(string? Stage, JsonElement? Result, BackupFailure? Error);

internal sealed record BackupFailure(string? Reason, string? Message, string? SafetyBackupId);

internal sealed record BackupCreated(string BackupId, string? Status, long TotalBytes, string? ExpiresAt = null);

internal sealed record BackupListed(IReadOnlyList<BackupEntry> Backups);

internal sealed record BackupEntry(string Id, string Kind, string CreatedAt, string? OrvanoVersion, long TotalBytes, bool Usable, string? Reason);

internal sealed record BackupVerified(string BackupId, string Kind, string CreatedAt, string? OrvanoVersion, long TotalBytes);

internal sealed record BackupRestored(string BackupId, string? SafetyBackupId, string? BackupVersion, string? OrvanoVersion);

internal sealed record BackupAbandoned(bool Abandoned);

// ---- What orvano server backup, backups and restore print with --json (spec 0092, AC-16) --------------------------

internal sealed record ServerBackupResult(string BackupId, string Status, long TotalBytes);

internal sealed record ServerBackupsResult(string Location, IReadOnlyList<BackupEntry> Backups);

internal sealed record ServerRestoreResult(string BackupId, string? SafetyBackupId, string? BackupVersion, string? OrvanoVersion, string Url);

internal sealed record ServerAbandonResult(bool Abandoned);

internal sealed record ServerBackupPlan(bool DryRun, string Dir, string? BackupId, IReadOnlyList<string> Commands, IReadOnlyList<string> Steps);

// ---- What the upgrade commands inside the orvano image print (spec 0095, AC-6, AC-8) --------------------------------

internal sealed record InstanceStatus(
    string? OrvanoVersion,
    string? MinimumUpgradeFrom,
    InstanceDatabase? Database,
    InstanceMigrations? Migrations,
    bool? Claimed,
    bool RestoreUnfinished,
    InstanceBackups? Backups,
    InstanceDisk? Disk);

internal sealed record InstanceDatabase(bool Reachable, string? ServerVersion);

internal sealed record InstanceMigrations(string? State, IReadOnlyList<InstanceSchema>? Schemas);

internal sealed record InstanceSchema(string? Schema, int Applied, int Pending, int Unknown, IReadOnlyList<string>? UnknownIds);

internal sealed record InstanceBackups(bool Enabled, bool Running, InstanceRun? LastSucceeded, InstanceRun? LastFailed);

internal sealed record InstanceRun(string? Id, string? Kind, string? FinishedAt);

internal sealed record InstanceDisk(long? WorkFreeBytes, long? WorkNeededBytes, long? TargetFreeBytes, long? EstimateBytes);

internal sealed record InstanceMigrated(int MigrationsApplied, string? State);

// ---- What orvano server upgrade, rollback and status print with --json (spec 0095, AC-11 to AC-17) --------------

internal sealed record ServerUpgradeResult(string FromVersion, string ToVersion, string? BackupId, string? BackupExpiresAt, int? MigrationsApplied, string RollbackCommand);

internal sealed record ServerUpgradeCurrent(string Version, bool AlreadyRunning);

internal sealed record ServerUpgradePlan(bool DryRun, string Dir, string FromVersion, string ToVersion, IReadOnlyList<string> Commands, IReadOnlyList<string> Steps);

internal sealed record ServerRollbackResult(string FromVersion, string ToVersion, string BackupId, string? SafetyBackupId, string Url);

internal sealed record ServerStatusService(string Service, string State, string? Health, string? Image, string? RunningFor);

internal sealed record ServerStatusResult(
    string Dir,
    string PinnedVersion,
    string CliVersion,
    IReadOnlyList<ServerStatusService> Services,
    InstanceStatus? Instance,
    string? InstanceNote,
    UpgradeRecord? LastUpgrade,
    bool Healthy,
    IReadOnlyList<string> Problems);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DictionaryKeyPolicy = JsonKnownNamingPolicy.Unspecified,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ServerSetupStatus))]
[JsonSerializable(typeof(ServerClaimRequest))]
[JsonSerializable(typeof(ServerSessionBody))]
[JsonSerializable(typeof(ServerSmtpRequest))]
[JsonSerializable(typeof(ServerTestEmailRequest))]
[JsonSerializable(typeof(ServerInitResult))]
[JsonSerializable(typeof(ServerPlanResult))]
[JsonSerializable(typeof(BackupLine))]
[JsonSerializable(typeof(BackupCreated))]
[JsonSerializable(typeof(BackupListed))]
[JsonSerializable(typeof(BackupVerified))]
[JsonSerializable(typeof(BackupRestored))]
[JsonSerializable(typeof(BackupAbandoned))]
[JsonSerializable(typeof(ServerBackupResult))]
[JsonSerializable(typeof(ServerBackupsResult))]
[JsonSerializable(typeof(ServerRestoreResult))]
[JsonSerializable(typeof(ServerAbandonResult))]
[JsonSerializable(typeof(ServerBackupPlan))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(InstanceStatus))]
[JsonSerializable(typeof(InstanceMigrated))]
[JsonSerializable(typeof(UpgradeRecord))]
[JsonSerializable(typeof(ServerRelease))]
[JsonSerializable(typeof(ServerUpgradeResult))]
[JsonSerializable(typeof(ServerUpgradeCurrent))]
[JsonSerializable(typeof(ServerUpgradePlan))]
[JsonSerializable(typeof(ServerRollbackResult))]
[JsonSerializable(typeof(ServerStatusResult))]
internal sealed partial class ServerJsonContext : JsonSerializerContext;
