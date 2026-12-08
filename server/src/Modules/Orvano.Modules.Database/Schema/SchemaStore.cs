using Npgsql;
using Orvano.Modules.Database.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Schema;

/// <summary>One project's schema document and its version, as read from <c>db_meta.schemas</c>.</summary>
/// <param name="Version">0 before any migration.</param>
/// <param name="Document">The tables.</param>
/// <param name="UpdatedAt">The last apply, or <see langword="null"/> at version 0.</param>
internal sealed record StoredSchema(int Version, SchemaDocument Document, DateTimeOffset? UpdatedAt)
{
    public static StoredSchema Empty { get; } = new(0, SchemaDocument.Empty, null);
}

/// <summary>
/// <c>db_meta.schemas</c> (spec 0028, "Data model"): read under the project wall, and locked and written only by an
/// apply, in the same transaction as its DDL. A project with no row is version 0 with no tables.
/// </summary>
internal static class SchemaStore
{
    private const string Select = "SELECT version, document::text, updated_at FROM db_meta.schemas WHERE project_id = $1";

    private const string Ensure = """
        INSERT INTO db_meta.schemas (project_id, version, document, updated_at) VALUES ($1, 0, $2, $3)
        ON CONFLICT (project_id) DO NOTHING
        """;

    private const string Update = "UPDATE db_meta.schemas SET version = $2, document = $3, updated_at = $4 WHERE project_id = $1";

    public static async Task<StoredSchema> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken) =>
        await ReadAsync(connection, transaction, projectId, Select, cancellationToken).ConfigureAwait(false) ?? StoredSchema.Empty;

    /// <summary>Makes the row if missing, then locks it (<c>FOR UPDATE</c>) and reads it. Only an apply calls this.</summary>
    public static async Task<StoredSchema> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using (var command = new NpgsqlCommand(Ensure, connection, transaction))
        {
            command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
            command.Parameters.Add(DbMetaSql.Json(SchemaDocument.Empty.ToJson()));
            command.Parameters.Add(DbMetaSql.Time(now));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return await ReadAsync(connection, transaction, projectId, Select + " FOR UPDATE", cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The schema row of the project {projectId} is missing right after it was made.");
    }

    public static async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, int version, SchemaDocument document, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Update, connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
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

    private static async Task<StoredSchema?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(DbMetaSql.Uuid(projectId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var version = reader.GetInt32(0);
        return new StoredSchema(version, SchemaDocument.FromJson(reader.GetString(1)), version == 0 ? null : DbMetaSql.Timestamp(reader, 2));
    }
}
