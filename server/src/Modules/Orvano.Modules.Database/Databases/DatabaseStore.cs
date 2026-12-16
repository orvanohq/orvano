using Npgsql;
using NpgsqlTypes;
using Orvano.Modules.Database.Persistence;
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Databases;

/// <summary>One stored database: a row of <c>db_meta.databases</c> (spec 0094, "Data model"). <c>default</c> is never one.</summary>
internal sealed record DatabaseRecord(DatabaseId Id, string Name, string Type, DateTimeOffset CreatedAt, string CreatedByType, Guid? CreatedById);

/// <summary>
/// <c>db_meta.databases</c> and the table counts of <c>db_meta.schemas</c> (spec 0094): every query names the project
/// and runs inside a transaction whose project wall the caller set (<see cref="DbMetaSql.UseProjectAsync"/>).
/// </summary>
internal static class DatabaseStore
{
    private const string Columns = "id, name, type, created_at, created_by_type, created_by_id";

    /// <summary>
    /// The per project lock a create and a delete take before they count or name databases (spec 0094, AC-4), so two
    /// creates never pass the cap or both take one name.
    /// </summary>
    public static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = $"orvano.databases:{projectId}", NpgsqlDbType = NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The number of stored databases (<c>default</c> not counted).</summary>
    public static async Task<int> CountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT count(*) FROM db_meta.databases WHERE project_id = $1", connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>The stored database named <paramref name="name"/>, or null.</summary>
    public static async Task<DatabaseRecord?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string name, bool forUpdate,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM db_meta.databases WHERE project_id = $1 AND name = $2{(forUpdate ? " FOR UPDATE" : "")}", connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Text(name));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>The stored databases whose name sorts after <paramref name="after"/> (all with null), by name, at most <paramref name="limit"/>.</summary>
    public static async Task<IReadOnlyList<DatabaseRecord>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string? after, int limit,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM db_meta.databases WHERE project_id = $1 AND ($2::text IS NULL OR name COLLATE \"C\" > $2::text) ORDER BY name COLLATE \"C\" LIMIT $3",
            connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Text(after));
        command.Parameters.Add(DbMetaSql.Integer(limit));
        var rows = new List<DatabaseRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    /// <summary>Every stored database of the project, by name.</summary>
    public static Task<IReadOnlyList<DatabaseRecord>> AllAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken) =>
        ListAsync(connection, transaction, projectId, null, int.MaxValue, cancellationToken);

    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DatabaseRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var command = new NpgsqlCommand("""
            INSERT INTO db_meta.databases (id, project_id, name, type, created_at, created_by_type, created_by_id)
            VALUES ($1, $2, $3, $4, $5, $6, $7)
            """, connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(record.Id.Value));
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Text(record.Name));
        command.Parameters.Add(DbMetaSql.Text(record.Type));
        command.Parameters.Add(DbMetaSql.Time(record.CreatedAt));
        command.Parameters.Add(DbMetaSql.Text(record.CreatedByType));
        command.Parameters.Add(DbMetaSql.NullableUuid(record.CreatedById));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the database <paramref name="id"/> still exists, holding its row <c>FOR SHARE</c> to the end of the
    /// caller's transaction, so a delete (which takes it <c>FOR UPDATE</c>) waits for the caller or has already gone
    /// (the review: a plan stored for a database a delete had just removed).
    /// </summary>
    public static async Task<bool> HoldAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DatabaseId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT 1 FROM db_meta.databases WHERE project_id = $1 AND id = $2 FOR SHARE", connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Uuid(id.Value));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    public static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DatabaseId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM db_meta.databases WHERE project_id = $1 AND id = $2", connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Uuid(id.Value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes every stored database row of a deleted project (<c>db.forget_project</c>).</summary>
    public static async Task DeleteProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM db_meta.databases WHERE project_id = $1", connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The number of tables in each named database's schema document (spec 0094, AC-1): a database with no document
    /// row has none.
    /// </summary>
    public static async Task<IReadOnlyDictionary<DatabaseId, int>> TableCountsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        IReadOnlyList<DatabaseId> databases, CancellationToken cancellationToken)
    {
        var counts = new Dictionary<DatabaseId, int>();
        if (databases.Count == 0)
        {
            return counts;
        }

        await using var command = new NpgsqlCommand(
            "SELECT database_id, document::text FROM db_meta.schemas WHERE project_id = $1 AND database_id = ANY($2)", connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(new NpgsqlParameter { Value = databases.Select(d => d.Value).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            counts[DatabaseId.From(reader.GetGuid(0))] = SchemaDocument.FromJson(reader.GetString(1)).Tables.Count;
        }

        return counts;
    }

    private static DatabaseRecord Read(NpgsqlDataReader reader) => new(
        DatabaseId.From(reader.GetGuid(0)),
        reader.GetString(1),
        reader.GetString(2),
        DbMetaSql.Timestamp(reader, 3),
        reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetGuid(5));
}
