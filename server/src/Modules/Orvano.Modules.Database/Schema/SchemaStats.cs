using Npgsql;
using Orvano.Infrastructure.Database;

namespace Orvano.Modules.Database.Schema;

/// <summary>Each table's estimated row count, for the console's table panel (spec 0037, AC-3).</summary>
/// <param name="Tables">Every table of the schema, in the order <c>schema.get</c> answers them.</param>
internal sealed record SchemaStats(IReadOnlyList<TableStats> Tables);

/// <summary>One table's estimated row count.</summary>
/// <param name="Name">The table name.</param>
/// <param name="RowEstimate">
/// Postgres's live row estimate for the table (its statistics, not a count): it lags a moment behind each change and
/// reads 0 after a database crash until autovacuum runs. 0 when Postgres holds no statistics for the table.
/// </param>
internal sealed record TableStats(string Name, long RowEstimate);

/// <summary>Reads the statistics catalog for one project's tables. Catalog SQL only: it reads no row of a project table.</summary>
internal static class SchemaStatsReader
{
    /// <summary>
    /// Every table of <paramref name="document"/> with Postgres's live row estimate, in the document's order. Names in the
    /// statistics that the document does not hold (none should exist) are left out; a table without statistics is 0.
    /// </summary>
    public static async Task<SchemaStats> ReadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Databases.TargetDatabase database,
        SchemaDocument document,
        CancellationToken cancellationToken)
    {
        if (document.Tables.Count == 0)
        {
            return new SchemaStats([]);
        }

        var estimates = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var command = new NpgsqlCommand(
            "SELECT relname::text, n_live_tup FROM pg_catalog.pg_stat_user_tables WHERE schemaname = $1",
            connection,
            transaction))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = ProjectSchema.SchemaName(database.Project, database.Id) });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                estimates[reader.GetString(0)] = Math.Max(0, reader.GetInt64(1));
            }
        }

        return new SchemaStats([.. document.Tables.Select(t => new TableStats(t.Name, estimates.GetValueOrDefault(t.Name)))]);
    }
}
