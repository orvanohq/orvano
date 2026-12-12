using System.Security.Cryptography;
using System.Text.Json;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Changes;

/// <summary>
/// The fingerprint an approval binds a migration plan with (spec 0061, AC-21): the SHA-256 of the UTF-8 JSON array
/// <c>["orvano.migration.v1", "&lt;mig_ id&gt;", &lt;base_version&gt;, "&lt;operations JSON&gt;", ["&lt;confirm, sorted&gt;", …], "&lt;statement&gt;", …]</c>,
/// written with the default <see cref="Utf8JsonWriter"/> escaping. A plan is immutable, so the digest only changes when
/// its row is altered.
/// </summary>
internal static class MigrationDigest
{
    private const string Version = "orvano.migration.v1";

    public static byte[] Of(MigrationId id, int baseVersion, string operationsJson, IReadOnlyList<string> confirm, IReadOnlyList<string> statements)
    {
        ArgumentNullException.ThrowIfNull(operationsJson);
        ArgumentNullException.ThrowIfNull(confirm);
        ArgumentNullException.ThrowIfNull(statements);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(Version);
            writer.WriteStringValue(id.ToString());
            writer.WriteNumberValue(baseVersion);
            writer.WriteStringValue(operationsJson);
            writer.WriteStartArray();
            foreach (var name in confirm.Order(StringComparer.Ordinal))
            {
                writer.WriteStringValue(name);
            }

            writer.WriteEndArray();
            foreach (var statement in statements)
            {
                writer.WriteStringValue(statement);
            }

            writer.WriteEndArray();
        }

        return SHA256.HashData(buffer.ToArray());
    }

    /// <summary>The digest of a stored plan.</summary>
    public static byte[] Of(MigrationRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return Of(record.Id, record.BaseVersion, record.OperationsJson, record.Confirm, record.Statements);
    }

    /// <summary>Whether a stored plan still hashes to the digest an approval recorded.</summary>
    public static bool Matches(MigrationRecord record, byte[] digest)
    {
        ArgumentNullException.ThrowIfNull(digest);
        return CryptographicOperations.FixedTimeEquals(Of(record), digest);
    }
}

/// <summary>
/// The server built title of a migration waiting for approval (spec 0061, AC-3): the most telling operation (the first
/// drop, else the first rules change, else the first operation), then " and N more changes". Never the agent's text.
/// </summary>
internal static class MigrationTitles
{
    public const int MaxLength = 300;

    public static string Of(IReadOnlyList<MigrationOperation> operations)
    {
        ArgumentNullException.ThrowIfNull(operations);
        if (operations.Count == 0)
        {
            return "Empty migration";
        }

        var lead = operations.FirstOrDefault(o => o.Type is OperationTypes.DropTable or OperationTypes.DropColumn)
            ?? operations.FirstOrDefault(o => o.Type == OperationTypes.SetRules)
            ?? operations[0];
        var title = Of(lead);
        var more = operations.Count - 1;
        if (more > 0)
        {
            title += more == 1 ? " and 1 more change" : $" and {more} more changes";
        }

        return title.Length <= MaxLength ? title : string.Concat(title.AsSpan(0, MaxLength - 1), "…");
    }

    public static string Of(MigrationOperation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var table = operation.Table ?? "?";
        return operation.Type switch
        {
            OperationTypes.CreateTable => $"Create table {table}",
            OperationTypes.RenameTable => $"Rename table {table} to {operation.NewName}",
            OperationTypes.DropTable => $"Drop table {table}",
            OperationTypes.AddColumn => $"Add column {operation.Column} to {table}",
            OperationTypes.RenameColumn => $"Rename column {operation.Column} to {operation.NewName} in {table}",
            OperationTypes.AlterColumn => $"Change column {operation.Column} in {table}",
            OperationTypes.DropColumn => $"Drop column {operation.Column} from {table}",
            OperationTypes.CreateIndex => $"Create an index on {table}",
            OperationTypes.DropIndex => operation.Index is { } index ? $"Drop index {index} from {table}" : $"Drop an index from {table}",
            OperationTypes.SetRules => $"Change permission rules of {table}",
            _ => $"Change {table}",
        };
    }
}
