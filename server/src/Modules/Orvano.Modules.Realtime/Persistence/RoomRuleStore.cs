using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using Orvano.Modules.Realtime.Rooms;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Realtime.Persistence;

/// <summary>Reads a project's room rules for the connections and the dispatcher (spec 0044, "Room rules", Loading).</summary>
internal sealed class RoomRuleStore(NpgsqlDataSource database)
{
    /// <summary>Every rule of the project, read in one short transaction behind the project wall.</summary>
    public async Task<IReadOnlyList<StoredRoomRule>> LoadAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var rows = new List<StoredRoomRule>();
        await using (var command = new NpgsqlCommand("SELECT prefix, \"join\", send FROM realtime.room_rules WHERE project_id = $1", connection, transaction))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = projectId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new StoredRoomRule(reader.GetString(0), reader.GetFieldValue<string[]>(1), reader.GetFieldValue<string[]>(2)));
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return rows;
    }

    /// <summary>Sets the project wall for the rest of the transaction.</summary>
    public static async Task UseProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var wall = new NpgsqlCommand("SELECT set_config('orvano.project_id', $1, true)", connection, transaction);
        wall.Parameters.Add(new NpgsqlParameter { Value = projectId.Value.ToString(), NpgsqlDbType = NpgsqlDbType.Text });
        await wall.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The per project lock room rule creates take before they count (spec 0044, "Data model").</summary>
    public static async Task LockRulesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = $"orvano.realtime.room_rules:{projectId}", NpgsqlDbType = NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static (NpgsqlConnection Connection, NpgsqlTransaction Transaction) Raw(RealtimeDbContext db, IDbContextTransaction transaction) =>
        ((NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)transaction.GetDbTransaction());
}
