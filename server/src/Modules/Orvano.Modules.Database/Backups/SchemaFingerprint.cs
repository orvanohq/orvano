using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Database.Databases;
using Orvano.Modules.Database.Persistence;
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Backups;

/// <summary>One database of a project as a backup sees it: its name, its ID and the tables of its schema document.</summary>
internal sealed record FingerprintDatabase(string Name, DatabaseId Id, IReadOnlyList<string> Tables);

/// <summary>
/// <see cref="ISchemaFingerprint"/> (spec 0092, AC-12; spec 0094, AC-21): for each database of the project,
/// <c>default</c> first and then by name, the UTF-8 bytes of its name, a <c>0x00</c> byte, its <c>dbs_</c> ID, a <c>0x00</c> byte, its tables' sorted lines
/// <c>table|column|type|type name|nullable</c> per column and <c>table|constraint|definition</c> per constraint joined by
/// newlines, and a <c>0x00</c> byte, all under one SHA-256. The tables come from each schema document, read under the
/// project wall; their columns and constraints from <c>pg_catalog</c> (readable by every login, so the app login needs
/// no right on the project's schemas). Creating, deleting or changing any database changes the fingerprint.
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
        var databases = await ReadAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var fingerprint = await ComputeAsync(connection, transaction, projectId, databases, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return fingerprint;
    }

    /// <summary>
    /// The project's databases in fingerprint order (<c>default</c> first, then by name) with their documents' tables,
    /// inside the caller's transaction under the project wall. With <paramref name="now"/> each document row is locked
    /// <c>FOR UPDATE</c> in that order, as a migration apply locks it.
    /// </summary>
    public static async Task<IReadOnlyList<FingerprintDatabase>> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        CancellationToken cancellationToken, DateTimeOffset? now = null)
    {
        var databases = new List<(string Name, DatabaseId Id)> { (DatabaseNames.Default, DatabaseId.DefaultOf(projectId)) };
        databases.AddRange((await DatabaseStore.AllAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
            .OrderBy(d => d.Name, StringComparer.Ordinal).Select(d => (d.Name, d.Id)));
        var read = new List<FingerprintDatabase>(databases.Count);
        foreach (var (name, id) in databases)
        {
            var schema = now is { } at
                ? await SchemaStore.LockAsync(connection, transaction, projectId, id, at, cancellationToken).ConfigureAwait(false)
                : await SchemaStore.ReadAsync(connection, transaction, projectId, id, cancellationToken).ConfigureAwait(false);
            read.Add(new FingerprintDatabase(name, id, [.. schema.Document.Tables.Select(t => t.Name).Order(StringComparer.Ordinal)]));
        }

        return read;
    }

    /// <summary>The fingerprint of <paramref name="databases"/>, in the order given, inside the caller's transaction.</summary>
    public static async Task<string> ComputeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        IReadOnlyList<FingerprintDatabase> databases, CancellationToken cancellationToken)
    {
        // pg_get_constraintdef qualifies names by the search path, so it is fixed for the transaction.
        await using (var path = new NpgsqlCommand("SELECT set_config('search_path', 'pg_catalog', true)", connection, transaction))
        {
            await path.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] separator = [0];
        foreach (var entry in databases)
        {
            var lines = new List<string>();
            await using (var command = new NpgsqlCommand(Lines, connection, transaction))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = ProjectSchema.SchemaName(projectId, entry.Id), NpgsqlDbType = NpgsqlDbType.Text });
                command.Parameters.Add(new NpgsqlParameter { Value = entry.Tables.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    lines.Add(reader.GetString(0));
                }
            }

            lines.Sort(StringComparer.Ordinal);
            hash.AppendData(Encoding.UTF8.GetBytes(entry.Name));
            hash.AppendData(separator);

            // The ID too: a database deleted and made again under its name with the same tables is another schema, which the dump does not hold.
            hash.AppendData(Encoding.UTF8.GetBytes(entry.Id.ToString()));
            hash.AppendData(separator);
            hash.AppendData(Encoding.UTF8.GetBytes(string.Join('\n', lines)));
            hash.AppendData(separator);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
