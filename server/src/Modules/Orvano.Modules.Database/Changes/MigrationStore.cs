using Npgsql;
using Orvano.Modules.Database.Persistence;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Changes;

/// <summary>Who planned or applied a migration, as the audit row records the caller.</summary>
/// <param name="Type">The actor type's stored name.</param>
/// <param name="Id">The caller's UUID, or <see langword="null"/>.</param>
/// <param name="Name">The caller's name then, or <see langword="null"/>.</param>
internal sealed record StoredActor(string Type, Guid? Id, string? Name)
{
    public static StoredActor From(Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return new StoredActor(actor.Type.ToName(), actor.Id, actor.Name);
    }
}

/// <summary>One row of <c>db_meta.migrations</c>.</summary>
internal sealed record MigrationRecord(
    MigrationId Id,
    string Status,
    string? Description,
    string OperationsJson,
    IReadOnlyList<string> Statements,
    string WarningsJson,
    IReadOnlyList<string> Confirm,
    IReadOnlyList<string> Tables,
    int BaseVersion,
    int? Version,
    StoredActor PlannedBy,
    StoredActor? AppliedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? AppliedAt,
    Guid? ApprovalId = null,
    DatabaseId DatabaseId = default);

/// <summary>The status filter of <c>migration.list</c>.</summary>
internal enum MigrationFilter
{
    Planned,
    Applied,
    Expired,
}

/// <summary>
/// <c>db_meta.migrations</c> (spec 0028, "Data model"): every query names the project and runs under its wall; a
/// migration belongs to one database (spec 0094, AC-13), and its ID is global, so a read by ID answers its database. Expiry
/// is judged against the clock the caller passes, so tests can move time.
/// </summary>
internal static class MigrationStore
{
    public const int TrimBatchSize = 1_000;

    private const string Columns = """
        id, status, description, operations::text, statements, warnings::text, confirm, tables, base_version, version,
        planned_by_type, planned_by_id, planned_by_name, applied_by_type, applied_by_id, applied_by_name,
        created_at, expires_at, applied_at, approval_id, database_id
        """;

    private const string Insert = """
        INSERT INTO db_meta.migrations (id, project_id, status, description, operations, statements, warnings, confirm, tables,
            base_version, planned_by_type, planned_by_id, planned_by_name, created_at, expires_at, updated_at, database_id)
        VALUES ($1, $2, 'planned', $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $13, $15)
        """;

    private const string MarkApplied = """
        UPDATE db_meta.migrations
        SET status = 'applied', version = $3, applied_by_type = $4, applied_by_id = $5, applied_by_name = $6, applied_at = $7, updated_at = $7, approval_id = $8
        WHERE project_id = $1 AND id = $2
        """;

    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, MigrationRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var command = new NpgsqlCommand(Insert, connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(record.Id.Value));
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Text(record.Description));
        command.Parameters.Add(DbMetaSql.Json(record.OperationsJson));
        command.Parameters.Add(DbMetaSql.TextArray(record.Statements));
        command.Parameters.Add(DbMetaSql.Json(record.WarningsJson));
        command.Parameters.Add(DbMetaSql.TextArray(record.Confirm));
        command.Parameters.Add(DbMetaSql.TextArray(record.Tables));
        command.Parameters.Add(DbMetaSql.Integer(record.BaseVersion));
        command.Parameters.Add(DbMetaSql.Text(record.PlannedBy.Type));
        command.Parameters.Add(DbMetaSql.NullableUuid(record.PlannedBy.Id));
        command.Parameters.Add(DbMetaSql.Text(record.PlannedBy.Name));
        command.Parameters.Add(DbMetaSql.Time(record.CreatedAt));
        command.Parameters.Add(DbMetaSql.Time(record.ExpiresAt));
        command.Parameters.Add(DbMetaSql.Uuid(record.DatabaseId.Value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads one migration of the project, optionally locking it (<c>FOR UPDATE</c>).</summary>
    public static async Task<MigrationRecord?> GetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, MigrationId id, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM db_meta.migrations WHERE project_id = $1 AND id = $2{(forUpdate ? " FOR UPDATE" : "")}", connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>One database's migrations, newest first, after the keyset <paramref name="before"/>.</summary>
    public static async Task<IReadOnlyList<MigrationRecord>> ListAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ProjectId projectId,
        DatabaseId database,
        MigrationFilter? filter,
        DateTimeOffset now,
        (DateTimeOffset CreatedAt, Guid Id)? before,
        int limit,
        CancellationToken cancellationToken)
    {
        var where = filter switch
        {
            MigrationFilter.Planned => " AND status = 'planned' AND expires_at > $2",
            MigrationFilter.Applied => " AND status = 'applied'",
            MigrationFilter.Expired => " AND status = 'planned' AND expires_at <= $2",
            _ => "",
        };
        var after = before is null ? "" : " AND (created_at, id) < ($4, $5)";
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM db_meta.migrations WHERE project_id = $1 AND database_id = $3{where}{after} ORDER BY created_at DESC, id DESC LIMIT {limit}",
            connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Time(now));
        command.Parameters.Add(DbMetaSql.Uuid(database.Value));
        if (before is { } keys)
        {
            command.Parameters.Add(DbMetaSql.Time(keys.CreatedAt));
            command.Parameters.Add(DbMetaSql.Uuid(keys.Id));
        }

        var rows = new List<MigrationRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    /// <summary>Open plans: planned, not expired, and planned on the current version (spec 0028, AC-19).</summary>
    public static async Task<long> CountOpenAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DatabaseId database, int version, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM db_meta.migrations WHERE project_id = $1 AND status = 'planned' AND expires_at > $2 AND base_version = $3 AND database_id = $4",
            connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Time(now));
        command.Parameters.Add(DbMetaSql.Integer(version));
        command.Parameters.Add(DbMetaSql.Uuid(database.Value));
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public static async Task MarkAppliedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, MigrationId id, int version, StoredActor actor, DateTimeOffset now, Guid? approvalId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var command = new NpgsqlCommand(MarkApplied, connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Uuid(id.Value));
        command.Parameters.Add(DbMetaSql.Integer(version));
        command.Parameters.Add(DbMetaSql.Text(actor.Type));
        command.Parameters.Add(DbMetaSql.NullableUuid(actor.Id));
        command.Parameters.Add(DbMetaSql.Text(actor.Name));
        command.Parameters.Add(DbMetaSql.Time(now));
        command.Parameters.Add(DbMetaSql.NullableUuid(approvalId));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, MigrationId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM db_meta.migrations WHERE project_id = $1 AND id = $2", connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Uuid(id.Value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes one database's migrations, planned and applied (spec 0094, AC-7).</summary>
    public static async Task<int> DeleteDatabaseAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DatabaseId database, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM db_meta.migrations WHERE project_id = $1 AND database_id = $2", connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Uuid(database.Value));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<int> DeleteProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM db_meta.migrations WHERE project_id = $1", connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes up to <see cref="TrimBatchSize"/> planned rows that expired before <paramref name="cutOff"/>.</summary>
    public static async Task<int> TrimBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DateTimeOffset cutOff, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            DELETE FROM db_meta.migrations WHERE id IN (
                SELECT id FROM db_meta.migrations WHERE project_id = $1 AND status = 'planned' AND expires_at < $2 LIMIT {TrimBatchSize})
            """, connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Time(cutOff));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static MigrationRecord Read(NpgsqlDataReader reader) => new(
        MigrationId.From(reader.GetGuid(0)),
        reader.GetString(1),
        DbMetaSql.NullableString(reader, 2),
        reader.GetString(3),
        reader.GetFieldValue<string[]>(4),
        reader.GetString(5),
        reader.GetFieldValue<string[]>(6),
        reader.GetFieldValue<string[]>(7),
        reader.GetInt32(8),
        reader.IsDBNull(9) ? null : reader.GetInt32(9),
        new StoredActor(reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetGuid(11), DbMetaSql.NullableString(reader, 12)),
        reader.IsDBNull(13) ? null : new StoredActor(reader.GetString(13), reader.IsDBNull(14) ? null : reader.GetGuid(14), DbMetaSql.NullableString(reader, 15)),
        DbMetaSql.Timestamp(reader, 16),
        DbMetaSql.Timestamp(reader, 17),
        reader.IsDBNull(18) ? null : DbMetaSql.Timestamp(reader, 18),
        reader.IsDBNull(19) ? null : reader.GetGuid(19),
        DatabaseId.From(reader.GetGuid(20)));
}
