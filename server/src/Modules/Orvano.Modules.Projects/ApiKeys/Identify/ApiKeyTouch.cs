using Npgsql;
using NpgsqlTypes;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.ApiKeys.Identify;

/// <summary>
/// Records that a live key was used (spec 0013, "The touch", AC-15): one short transaction on the app login behind
/// the project wall that sets <c>last_used_at</c> and nothing else. A row held by a rename, revoke or roll, or by
/// another touch at the same moment, is skipped rather than waited on. No event and no audit row: a named exception to
/// the outbox rule.
/// </summary>
internal sealed class ApiKeyTouch(NpgsqlDataSource database)
{
    private const string Wall = "SELECT set_config('orvano.project_id', $1, true)";

    private const string Update = """
        UPDATE projects.api_keys SET last_used_at = $1
        WHERE id = (SELECT id FROM projects.api_keys WHERE id = $2 AND (last_used_at IS NULL OR last_used_at < $3) FOR UPDATE SKIP LOCKED)
        """;

    /// <summary>Writes <paramref name="now"/> when the stored time is empty or older than <paramref name="staleBefore"/>.</summary>
    public async Task TouchAsync(ProjectId projectId, ApiKeyId keyId, DateTimeOffset now, DateTimeOffset staleBefore, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var wall = new NpgsqlCommand(Wall, connection, transaction))
        {
            wall.Parameters.Add(new NpgsqlParameter { Value = projectId.Value.ToString(), NpgsqlDbType = NpgsqlDbType.Text });
            await wall.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var update = new NpgsqlCommand(Update, connection, transaction))
        {
            update.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            update.Parameters.Add(new NpgsqlParameter { Value = keyId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            update.Parameters.Add(new NpgsqlParameter { Value = staleBefore, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
