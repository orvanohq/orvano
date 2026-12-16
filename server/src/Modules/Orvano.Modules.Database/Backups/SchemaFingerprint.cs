using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Database.Persistence;
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Backups;

/// <summary>
/// <see cref="ISchemaFingerprint"/> (spec 0092, AC-12): the tables of the project's schema document, read under the
/// project wall, then their columns and constraints from <c>pg_catalog</c> (readable by every login, so the app login
/// needs no right on the project's schema): one line <c>table|column|type|type name|nullable</c> per column and
/// <c>table|constraint|definition</c> per constraint, sorted, hashed with SHA-256.
/// </summary>
internal sealed class SchemaFingerprint(NpgsqlDataSource database) : ISchemaFingerprint
{
    private const string Lines = """
        SELECT c.relname || '|' || a.attname || '|' || pg_catalog.format_type(a.atttypid, a.atttypmod) || '|' || t.typname || '|'
               || CASE WHEN a.attnotnull THEN 'NO' ELSE 'YES' END
          FROM pg_catalog.pg_attribute a
          JOIN pg_catalog.pg_class c ON c.oid = a.attrelid
          JOIN pg_catalog.pg_type t ON t.oid = a.atttypid
         WHERE c.relnamespace = pg_catalog.to_regnamespace($1) AND c.relname = ANY($2) AND a.attnum > 0 AND NOT a.attisdropped
        UNION ALL
        SELECT c.relname || '|' || con.conname || '|' || pg_catalog.pg_get_constraintdef(con.oid)
          FROM pg_catalog.pg_constraint con
          JOIN pg_catalog.pg_class c ON c.oid = con.conrelid
         WHERE c.relnamespace = pg_catalog.to_regnamespace($1) AND c.relname = ANY($2)
        """;

    public async Task<string> ComputeAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DbMetaSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var schema = await SchemaStore.ReadAsync(connection, transaction, projectId, DatabaseId.DefaultOf(projectId), cancellationToken).ConfigureAwait(false);
        var fingerprint = await ComputeAsync(connection, transaction, projectId, [.. schema.Document.Tables.Select(t => t.Name)], cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return fingerprint;
    }

    /// <summary>The fingerprint of <paramref name="tables"/> in the project's schema, inside the caller's transaction.</summary>
    public static async Task<string> ComputeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, IReadOnlyList<string> tables, CancellationToken cancellationToken)
    {
        // pg_get_constraintdef qualifies names by the search path, so it is fixed for the transaction.
        await using (var path = new NpgsqlCommand("SELECT set_config('search_path', 'pg_catalog', true)", connection, transaction))
        {
            await path.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var lines = new List<string>();
        await using (var command = new NpgsqlCommand(Lines, connection, transaction))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = ProjectSchema.SchemaName(projectId, DatabaseId.DefaultOf(projectId)), NpgsqlDbType = NpgsqlDbType.Text });
            command.Parameters.Add(new NpgsqlParameter { Value = tables.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                lines.Add(reader.GetString(0));
            }
        }

        lines.Sort(StringComparer.Ordinal);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }
}
