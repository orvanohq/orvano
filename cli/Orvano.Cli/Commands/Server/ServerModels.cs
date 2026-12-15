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

internal sealed record BackupCreated(string BackupId, string? Status, long TotalBytes);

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
internal sealed partial class ServerJsonContext : JsonSerializerContext;
