using Npgsql;
using NpgsqlTypes;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// One read only statement on a module's own platform tables for one project (spec 0084, AC-5): a short read only
/// transaction on the app login with the project wall set, the way the jobs open it. For counts a module answers through
/// <c>Orvano.Contracts</c>; never for tenant SQL, which goes through <c>ICallerDatabase</c>.
/// </summary>
public static class WalledRead
{
    /// <summary>
    /// Runs <paramref name="sql"/> for <paramref name="projectId"/>, which is its <c>$1</c> (a <c>uuid</c>), followed by
    /// <paramref name="parameters"/> as <c>$2</c> and on, and answers <paramref name="read"/> of its first row.
    /// </summary>
    public static async Task<T> SingleAsync<T>(NpgsqlDataSource database, ProjectId projectId, string sql, Func<NpgsqlDataReader, T> read,
        CancellationToken cancellationToken, params NpgsqlParameter[] parameters)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(parameters);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
        {
            await readOnly.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var wall = new NpgsqlCommand("SELECT set_config('orvano.project_id', $1, true)", connection, transaction))
        {
            wall.Parameters.Add(new NpgsqlParameter { Value = projectId.Value.ToString(), NpgsqlDbType = NpgsqlDbType.Text });
            await wall.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        T result;
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = projectId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            command.Parameters.AddRange(parameters);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The walled read answered no row.");
            }

            result = read(reader);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>A <c>timestamptz</c> parameter.</summary>
    public static NpgsqlParameter Time(DateTimeOffset value) => new() { Value = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };
}
