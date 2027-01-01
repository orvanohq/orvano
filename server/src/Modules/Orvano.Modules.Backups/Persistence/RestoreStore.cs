using Npgsql;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Backups.Persistence;

/// <summary>One <c>backups.restores</c> row: one project's rows restored from a backup (spec 0092, AC-11 and AC-13).</summary>
internal sealed record ProjectRestore(
    RestoreId Id,
    ProjectId ProjectId,
    BackupId? BackupId,
    BackupId? SafetyBackupId,
    string Status,
    AccountId RequestedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    int? Tables,
    long? Rows,
    string? FailureReason);

/// <summary>
/// <c>backups.restores</c>, read and written with plain Npgsql on the app login. No project wall: every read here
/// filters by <c>project_id</c>.
/// </summary>
internal static class RestoreStore
{
    private const string Columns = """
        id, project_id, backup_id, safety_backup_id, status, requested_by, created_at, started_at, finished_at, tables, rows, failure_reason
        """;

    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectRestore restore, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO backups.restores (id, project_id, backup_id, status, requested_by, created_at)
            VALUES ($1, $2, $3, $4, $5, $6)
            """, connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(restore.Id.Value));
        command.Parameters.Add(BackupsSql.Uuid(restore.ProjectId.Value));
        command.Parameters.Add(BackupsSql.Uuid(restore.BackupId?.Value));
        command.Parameters.Add(BackupsSql.Text(restore.Status));
        command.Parameters.Add(BackupsSql.Uuid(restore.RequestedBy.Value));
        command.Parameters.Add(BackupsSql.Time(restore.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One project's restore, or null for another project's or a missing one.</summary>
    public static async Task<ProjectRestore?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, ProjectId projectId, RestoreId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM backups.restores WHERE id = $1 AND project_id = $2", connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(id.Value));
        command.Parameters.Add(BackupsSql.Uuid(projectId.Value));
        return await ReadOneAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A restore by ID alone, for its job (which runs for whichever project the row names).</summary>
    public static async Task<ProjectRestore?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, RestoreId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM backups.restores WHERE id = $1", connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(id.Value));
        return await ReadOneAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Moves a queued restore to running; false when it was not queued.</summary>
    public static async Task<bool> StartAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, RestoreId id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("UPDATE backups.restores SET status = 'running', started_at = $2 WHERE id = $1 AND status = 'queued'", connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(id.Value));
        command.Parameters.Add(BackupsSql.Time(now));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>Records the safety backup taken before the load.</summary>
    public static async Task SetSafetyAsync(NpgsqlConnection connection, RestoreId id, BackupId safety, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("UPDATE backups.restores SET safety_backup_id = $2 WHERE id = $1", connection);
        command.Parameters.Add(BackupsSql.Uuid(id.Value));
        command.Parameters.Add(BackupsSql.Uuid(safety.Value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<bool> SucceedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, RestoreId id, DateTimeOffset now, int tables, long rows, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE backups.restores SET status = 'succeeded', finished_at = $2, tables = $3, rows = $4 WHERE id = $1 AND status = 'running'
            """, connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(id.Value));
        command.Parameters.Add(BackupsSql.Time(now));
        command.Parameters.Add(BackupsSql.Integer(tables));
        command.Parameters.Add(BackupsSql.Bigint(rows));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public static async Task<bool> FailAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, RestoreId id, DateTimeOffset now, string reason, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE backups.restores SET status = 'failed', finished_at = $2, failure_reason = $3 WHERE id = $1 AND status IN ('queued', 'running')
            """, connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(id.Value));
        command.Parameters.Add(BackupsSql.Time(now));
        command.Parameters.Add(BackupsSql.Text(reason));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>Whether a queued or running restore names the backup.</summary>
    public static async Task<bool> AnyOpenForAsync(NpgsqlConnection connection, BackupId backupId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM backups.restores WHERE status IN ('queued', 'running') AND (backup_id = $1 OR safety_backup_id = $1))
            """, connection);
        command.Parameters.Add(BackupsSql.Uuid(backupId.Value));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    /// <summary>The IDs of restores marked running (a crash left them), for the job to fail as interrupted.</summary>
    public static async Task<List<RestoreId>> RunningIdsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT id FROM backups.restores WHERE status = 'running'", connection);
        var ids = new List<RestoreId>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(RestoreId.From(reader.GetGuid(0)));
        }

        return ids;
    }

    private static async Task<ProjectRestore?> ReadOneAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new ProjectRestore(
            RestoreId.From(reader.GetGuid(0)),
            ProjectId.From(reader.GetGuid(1)),
            reader.IsDBNull(2) ? null : BackupId.From(reader.GetGuid(2)),
            reader.IsDBNull(3) ? null : BackupId.From(reader.GetGuid(3)),
            reader.GetString(4),
            AccountId.From(reader.GetGuid(5)),
            reader.GetFieldValue<DateTimeOffset>(6),
            reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
            reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
            reader.IsDBNull(9) ? null : reader.GetInt32(9),
            reader.IsDBNull(10) ? null : reader.GetInt64(10),
            reader.IsDBNull(11) ? null : reader.GetString(11));
    }
}
