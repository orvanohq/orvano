using Npgsql;
using Orvano.Modules.Database.Databases;
using Orvano.Modules.Database.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Schema;

/// <summary>One database's schema document and its version, as read from <c>db_meta.schemas</c>.</summary>
/// <param name="Version">0 before any migration.</param>
/// <param name="Document">The tables.</param>
/// <param name="UpdatedAt">The last apply, or <see langword="null"/> at version 0.</param>
internal sealed record StoredSchema(int Version, SchemaDocument Document, DateTimeOffset? UpdatedAt)
{
    public static StoredSchema Empty { get; } = new(0, SchemaDocument.Empty, null);
}

/// <summary>
/// <c>db_meta.schemas</c> (spec 0028, "Data model"; spec 0094 keys it by database): read under the project wall, and
/// locked and written only by an apply, in the same transaction as its DDL, and by a database's create and delete. A
/// database with no row (only <c>default</c> before its first apply) is version 0 with no tables.
/// </summary>
internal static class SchemaStore
{
    private const string Select = "SELECT version, document::text, updated_at FROM db_meta.schemas WHERE project_id = $1 AND database_id = $2";

    private const string Ensure = """
        INSERT INTO db_meta.schemas (database_id, project_id, version, document, updated_at) VALUES ($2, $1, 0, $3, $4)
        ON CONFLICT (database_id) DO NOTHING
        """;

    private const string Update = "UPDATE db_meta.schemas SET version = $3, document = $4, updated_at = $5 WHERE project_id = $1 AND database_id = $2";

    public static async Task<StoredSchema> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DatabaseId database, CancellationToken cancellationToken) =>
        await ReadAsync(connection, transaction, projectId, database, Select, cancellationToken).ConfigureAwait(false) ?? StoredSchema.Empty;

    /// <summary>
    /// The schema of the database a request resolved. Only <c>default</c> can lack a row, so another database without one
    /// was deleted in between: <c>404</c> <c>db.database_not_found</c> (spec 0094, AC-11).
    /// </summary>
    public static async Task<StoredSchema> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TargetDatabase target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        return await ReadAsync(connection, transaction, target.Project, target.Id, Select, cancellationToken).ConfigureAwait(false)
            ?? (target.IsDefault ? StoredSchema.Empty : throw DatabaseDirectory.NotFound(target.Name));
    }

    /// <summary>
    /// Makes the row if missing (version 0, no tables), then locks it (<c>FOR UPDATE</c>, or <c>NOWAIT</c>) and reads
    /// it. An apply, a database create and a database delete call this.
    /// </summary>
    public static async Task<StoredSchema> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DatabaseId database, DateTimeOffset now, CancellationToken cancellationToken, bool noWait = false)
    {
        await EnsureAsync(connection, transaction, projectId, database, now, cancellationToken).ConfigureAwait(false);
        return await ReadAsync(connection, transaction, projectId, database, Select + (noWait ? " FOR UPDATE NOWAIT" : " FOR UPDATE"), cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The schema row of the database {database} is missing right after it was made.");
    }

    /// <summary>Makes the row at version 0 with no tables when missing (spec 0094, AC-5: a new database's row).</summary>
    public static async Task EnsureAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DatabaseId database, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Ensure, connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Uuid(database.Value));
        command.Parameters.Add(DbMetaSql.Json(SchemaDocument.Empty.ToJson()));
        command.Parameters.Add(DbMetaSql.Time(now));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DatabaseId database, int version, SchemaDocument document, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Update, connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Uuid(database.Value));
        command.Parameters.Add(DbMetaSql.Integer(version));
        command.Parameters.Add(DbMetaSql.Json(document.ToJson()));
        command.Parameters.Add(DbMetaSql.Time(now));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<int> DeleteProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM db_meta.schemas WHERE project_id = $1", connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes one database's row (spec 0094, AC-7).</summary>
    public static async Task DeleteDatabaseAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DatabaseId database, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM db_meta.schemas WHERE project_id = $1 AND database_id = $2", connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Uuid(database.Value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<StoredSchema?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DatabaseId database, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        command.Parameters.Add(DbMetaSql.Uuid(database.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var version = reader.GetInt32(0);
        return new StoredSchema(version, SchemaDocument.FromJson(reader.GetString(1)), version == 0 ? null : DbMetaSql.Timestamp(reader, 2));
    }
}
