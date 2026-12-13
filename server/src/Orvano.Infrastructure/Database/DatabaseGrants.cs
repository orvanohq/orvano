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
    public const string AppendOnly = "SELECT, INSERT";
    public const string ReadOnly = "SELECT";
    public const string NoUpdate = "SELECT, INSERT, DELETE";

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
                var rights = registration.InsertOnlyTables.Contains(table) ? InsertOnly
                    : registration.AppendOnlyTables.Contains(table) ? AppendOnly
                    : registration.ReadOnlyTables.Contains(table) ? ReadOnly
                    : registration.DeleteTables.Contains(table) ? NoUpdate
                    : FullRights;
                await ExecuteAsync(connection, transaction, $"REVOKE ALL ON TABLE {target} FROM {app}", cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, transaction, $"GRANT {rights} ON TABLE {target} TO {app}", cancellationToken).ConfigureAwait(false);
            }

            foreach (var function in await FunctionsAsync(connection, transaction, registration.Schema, registration.Functions, cancellationToken).ConfigureAwait(false))
            {
                await ExecuteAsync(connection, transaction, $"GRANT EXECUTE ON FUNCTION {schema}.{function} TO {app}", cancellationToken).ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<string>> TablesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            // Spec 0065: a partition gets no grant; the app login reaches it only through its parent.
            """
            SELECT t.tablename FROM pg_catalog.pg_tables t
              JOIN pg_catalog.pg_class c ON c.relname = t.tablename AND c.relnamespace = t.schemaname::regnamespace
             WHERE t.schemaname = $1 AND t.tablename <> $2 AND NOT c.relispartition
             ORDER BY t.tablename
            """, connection, transaction);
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

    // Each function's quoted name and argument types, such as relay_outbox(p_limit integer, p_now timestamp with time zone).
    private static async Task<List<string>> FunctionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        var functions = new List<string>();
        if (names.Count == 0)
        {
            return functions;
        }

        await using var command = new NpgsqlCommand(
            """
            SELECT quote_ident(p.proname) || '(' || pg_catalog.pg_get_function_identity_arguments(p.oid) || ')'
            FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname = $1 AND p.proname = ANY($2) ORDER BY 1
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = schema, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = names.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            functions.Add(reader.GetString(0));
        }

        return functions;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
