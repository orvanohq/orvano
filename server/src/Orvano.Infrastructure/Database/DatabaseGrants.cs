using Npgsql;
using NpgsqlTypes;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// Startup steps 3 and 5. Grants are derived state: migrations never name a role, and every start applies them again,
/// so a renamed login or a restore needs no repair by hand.
/// </summary>
internal static class DatabaseGrants
{
    public const string FullRights = "SELECT, INSERT, UPDATE, DELETE";
    public const string InsertOnly = "INSERT";

    public static async Task HardenAsync(NpgsqlConnection connection, DatabaseLogins logins, CancellationToken cancellationToken)
    {
        var database = ProjectWall.QuoteIdentifier(logins.Database);
        var app = ProjectWall.QuoteIdentifier(logins.AppUser);
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand($"REVOKE ALL ON DATABASE {database} FROM PUBLIC"),
                new NpgsqlBatchCommand($"GRANT CONNECT ON DATABASE {database} TO {app}"),
                new NpgsqlBatchCommand("REVOKE ALL ON SCHEMA public FROM PUBLIC"),
            },
        };
        await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task ApplyAsync(NpgsqlConnection connection, DatabaseLogins logins, IReadOnlyList<DatabaseSchemaRegistration> schemas, CancellationToken cancellationToken)
    {
        var app = ProjectWall.QuoteIdentifier(logins.AppUser);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        foreach (var registration in schemas)
        {
            var schema = ProjectWall.QuoteIdentifier(registration.Schema);
            await ExecuteAsync(connection, transaction, $"GRANT USAGE ON SCHEMA {schema} TO {app}", cancellationToken).ConfigureAwait(false);

            foreach (var table in await TablesAsync(connection, transaction, registration.Schema, cancellationToken).ConfigureAwait(false))
            {
                var target = $"{schema}.{ProjectWall.QuoteIdentifier(table)}";
                var rights = registration.InsertOnlyTables.Contains(table) ? InsertOnly : FullRights;
                await ExecuteAsync(connection, transaction, $"REVOKE ALL ON TABLE {target} FROM {app}", cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, transaction, $"GRANT {rights} ON TABLE {target} TO {app}", cancellationToken).ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<string>> TablesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT tablename FROM pg_catalog.pg_tables WHERE schemaname = $1 AND tablename <> $2 ORDER BY tablename", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = schema, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = OrvanoDbContextOptions.HistoryTable, NpgsqlDbType = NpgsqlDbType.Text });

        var tables = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
