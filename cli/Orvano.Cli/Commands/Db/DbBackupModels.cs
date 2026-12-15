using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orvano.Cli.Commands.Db;

/// <summary>The fields of <c>DbBackup</c> (spec 0092, AC-10) the CLI reads; the answer itself is printed whole.</summary>
internal sealed record DbBackupFields(string? Id, string? Kind, string? Status, long? TotalBytes, string? FailureReason);

/// <summary>The fields of <c>DbRestore</c> (spec 0092, AC-11) the CLI reads; the answer itself is printed whole.</summary>
internal sealed record DbRestoreFields(
    string? Id,
    string? BackupId,
    string? SafetyBackupId,
    string? Status,
    int? Tables,
    long? Rows,
    string? FailureReason,
    IReadOnlyList<string>? ReplacedTables);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DictionaryKeyPolicy = JsonKnownNamingPolicy.Unspecified,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(DbBackupFields))]
[JsonSerializable(typeof(DbRestoreFields))]
internal sealed partial class DbBackupJsonContext : JsonSerializerContext;
