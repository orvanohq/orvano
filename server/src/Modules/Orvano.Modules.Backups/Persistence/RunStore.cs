using Npgsql;
using Orvano.Modules.Backups.Engine;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Backups.Persistence;

/// <summary>The kinds of backup run (spec 0092, "Data model").</summary>
internal static class BackupKinds
{
    public const string Nightly = "nightly";

    public const string Manual = "manual";

    public const string PreRestore = "pre_restore";

    /// <summary>Taken by <c>orvano server upgrade</c> just before it migrates (spec 0095, AC-10).</summary>
    public const string PreUpgrade = "pre_upgrade";

    /// <summary>The fewest days a <c>pre_upgrade</c> backup is kept, so a rollback stays possible (spec 0095, AC-10).</summary>
    public const int PreUpgradeMinimumDays = 14;

    public const string Project = "project";

    public static IReadOnlyList<string> Instance { get; } = [Nightly, Manual, PreRestore, PreUpgrade];

    public static bool IsInstance(string kind, ProjectId? projectId) => projectId is null && kind != Project;

    /// <summary>How many days a backup of <paramref name="kind"/> is kept: the setting, and at least 14 for <c>pre_upgrade</c>.</summary>
    public static int RetentionDaysOf(string kind, int retentionDays) => kind == PreUpgrade ? Math.Max(retentionDays, PreUpgradeMinimumDays) : retentionDays;
}

/// <summary>The statuses of a run or a restore.</summary>
internal static class RunStatuses
{
    public const string Queued = "queued";

    public const string Running = "running";

    public const string Succeeded = "succeeded";

    public const string Failed = "failed";
}

/// <summary>The stable failure codes of a backup run (spec 0092, AC-6).</summary>
internal static class FailureReasons
{
    public const string Timeout = "timeout";

    public const string Interrupted = "interrupted";

    public const string DumpFailed = "dump_failed";

    public const string TargetUnavailable = "target_unavailable";

    public const string TargetUnwritable = "target_unwritable";

    public const string FenceBusy = "fence_busy";

    public const string OutOfSpace = "out_of_space";

    public const string Internal = "internal";
}

/// <summary>Who asked for a run: <c>account</c>, <c>agent_token</c> or <c>cli</c>; null type is the system.</summary>
internal sealed record RequestedBy(string Type, string? Id)
{
    public static RequestedBy Cli { get; } = new("cli", null);
}

/// <summary>One <c>backups.runs</c> row.</summary>
internal sealed record BackupRun(
    BackupId Id,
    string Kind,
    ProjectId? ProjectId,
    string Status,
    string Target,
    RequestedBy? RequestedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    DateTimeOffset? ExpiresAt,
    long? DatabaseBytes,
    long? FilesBytes,
    long? TotalBytes,
    string OrvanoVersion,
    string? MasterKeyId,
    string? FailureReason)
{
    public bool IsInstance => BackupKinds.IsInstance(Kind, ProjectId);
}

/// <summary>The sizes and times of a run that succeeded.</summary>
internal sealed record RunSucceeded(DateTimeOffset FinishedAt, DateTimeOffset ExpiresAt, long DatabaseBytes, long FilesBytes, long TotalBytes);

/// <summary>
/// <c>backups.runs</c> and <c>backups.run_projects</c> (spec 0092, "Data model"), read and written with plain Npgsql on
/// the app login. The tables have no project wall: every project read filters by <c>project_id</c> here.
/// </summary>
internal static class RunStore
{
    private const string Columns = """
        id, kind, project_id, status, target, requested_by_type, requested_by_id, created_at, started_at, finished_at,
        expires_at, database_bytes, files_bytes, total_bytes, orvano_version, master_key_id, failure_reason
        """;

    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BackupRun run, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            INSERT INTO backups.runs ({Columns})
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17)
            """, connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(run.Id.Value));
        command.Parameters.Add(BackupsSql.Text(run.Kind));
        command.Parameters.Add(BackupsSql.Uuid(run.ProjectId?.Value));
        command.Parameters.Add(BackupsSql.Text(run.Status));
        command.Parameters.Add(BackupsSql.Text(run.Target));
        command.Parameters.Add(BackupsSql.Text(run.RequestedBy?.Type, nullable: true));
        command.Parameters.Add(BackupsSql.Text(run.RequestedBy?.Id, nullable: true));
        command.Parameters.Add(BackupsSql.Time(run.CreatedAt));
        command.Parameters.Add(BackupsSql.Time(run.StartedAt));
        command.Parameters.Add(BackupsSql.Time(run.FinishedAt));
        command.Parameters.Add(BackupsSql.Time(run.ExpiresAt));
        command.Parameters.Add(BackupsSql.Bigint(run.DatabaseBytes));
        command.Parameters.Add(BackupsSql.Bigint(run.FilesBytes));
        command.Parameters.Add(BackupsSql.Bigint(run.TotalBytes));
        command.Parameters.Add(BackupsSql.Text(run.OrvanoVersion));
        command.Parameters.Add(BackupsSql.Text(run.MasterKeyId, nullable: true));
        command.Parameters.Add(BackupsSql.Text(run.FailureReason, nullable: true));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Moves a queued run to running; answers whether it was queued.</summary>
    public static async Task<bool> StartAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BackupId id, DateTimeOffset now, string masterKeyId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE backups.runs SET status = 'running', started_at = $2, master_key_id = $3 WHERE id = $1 AND status = 'queued'", connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(id.Value));
        command.Parameters.Add(BackupsSql.Time(now));
        command.Parameters.Add(BackupsSql.Text(masterKeyId));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public static async Task<bool> SucceedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BackupId id, RunSucceeded result, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE backups.runs SET status = 'succeeded', finished_at = $2, expires_at = $3, database_bytes = $4, files_bytes = $5, total_bytes = $6, failure_reason = NULL
             WHERE id = $1 AND status = 'running'
            """, connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(id.Value));
        command.Parameters.Add(BackupsSql.Time(result.FinishedAt));
        command.Parameters.Add(BackupsSql.Time(result.ExpiresAt));
        command.Parameters.Add(BackupsSql.Bigint(result.DatabaseBytes));
        command.Parameters.Add(BackupsSql.Bigint(result.FilesBytes));
        command.Parameters.Add(BackupsSql.Bigint(result.TotalBytes));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// Records a complete backup found on the target as <c>succeeded</c> (spec 0092, AC-15 step 8): inserts its row when
    /// the restored database lacks it, or ends its row as succeeded when the dump caught it running. Answers whether it
    /// changed anything. Its projects and fingerprints come from its manifest.
    /// </summary>
    public static async Task<bool> RecordCompleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Engine.BackupManifest manifest, string target,
        int retentionDays, CancellationToken cancellationToken)
    {
        var database = manifest.Files.Where(f => f.Role == "database").Sum(f => f.Bytes);
        var total = manifest.Files.Sum(f => f.Bytes);
        await using var command = new NpgsqlCommand($"""
            INSERT INTO backups.runs ({Columns})
            VALUES ($1, $2, $3, 'succeeded', $4, NULL, NULL, $5, $5, $6, $7, $8, $9, $10, $11, $12, NULL)
            ON CONFLICT (id) DO UPDATE SET status = 'succeeded', finished_at = excluded.finished_at, expires_at = excluded.expires_at,
                database_bytes = excluded.database_bytes, files_bytes = excluded.files_bytes, total_bytes = excluded.total_bytes, failure_reason = NULL
             WHERE backups.runs.status <> 'succeeded'
            """, connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(manifest.Id.Value));
        command.Parameters.Add(BackupsSql.Text(manifest.Kind));
        command.Parameters.Add(BackupsSql.Uuid(manifest.ProjectId?.Value));
        command.Parameters.Add(BackupsSql.Text(target));
        command.Parameters.Add(BackupsSql.Time(manifest.CreatedAt));
        command.Parameters.Add(BackupsSql.Time(manifest.FinishedAt));
        command.Parameters.Add(BackupsSql.Time(manifest.FinishedAt.AddDays(BackupKinds.RetentionDaysOf(manifest.Kind, retentionDays))));
        command.Parameters.Add(BackupsSql.Bigint(database));
        command.Parameters.Add(BackupsSql.Bigint(total - database));
        command.Parameters.Add(BackupsSql.Bigint(total));
        command.Parameters.Add(BackupsSql.Text(manifest.OrvanoVersion));
        command.Parameters.Add(BackupsSql.Text(manifest.MasterKeyId));
        var changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        await AddProjectsAsync(connection, transaction, manifest.Id, manifest.Projects, cancellationToken).ConfigureAwait(false);
        return changed;
    }

    /// <summary>Ends a queued or running run as failed; answers whether it was open.</summary>
    public static async Task<bool> FailAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BackupId id, DateTimeOffset now, string reason, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE backups.runs SET status = 'failed', finished_at = $2, failure_reason = $3, started_at = coalesce(started_at, $2)
             WHERE id = $1 AND status IN ('queued', 'running')
            """, connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(id.Value));
        command.Parameters.Add(BackupsSql.Time(now));
        command.Parameters.Add(BackupsSql.Text(reason));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public static async Task AddProjectsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BackupId id, IReadOnlyList<ManifestProject> projects, CancellationToken cancellationToken)
    {
        if (projects.Count == 0)
        {
            return;
        }

        await using var command = new NpgsqlCommand("""
            INSERT INTO backups.run_projects (run_id, project_id, fingerprint)
            SELECT $1, p, f FROM unnest($2::uuid[], $3::text[]) AS t(p, f)
            ON CONFLICT DO NOTHING
            """, connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(id.Value));
        command.Parameters.Add(BackupsSql.Array(projects.Select(p => p.Id.Value).ToArray(), NpgsqlTypes.NpgsqlDbType.Uuid));
        command.Parameters.Add(BackupsSql.Array(projects.Select(p => p.Fingerprint).ToArray(), NpgsqlTypes.NpgsqlDbType.Text));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<BackupRun?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, BackupId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM backups.runs WHERE id = $1", connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(id.Value));
        var runs = await ReadAsync(command, cancellationToken).ConfigureAwait(false);
        return runs.Count == 0 ? null : runs[0];
    }

    /// <summary>The fingerprint a run recorded for a project, or null.</summary>
    public static async Task<string?> FingerprintAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, BackupId id, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT fingerprint FROM backups.run_projects WHERE run_id = $1 AND project_id = $2", connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(id.Value));
        command.Parameters.Add(BackupsSql.Uuid(projectId.Value));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    /// <summary>
    /// Succeeded backups past <c>expires_at</c> (spec 0092, AC-7), except the newest succeeded instance backup and any
    /// a queued or running restore names.
    /// </summary>
    public static async Task<List<BackupRun>> ExpiredAsync(NpgsqlConnection connection, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT {Columns} FROM backups.runs r
            WHERE r.status = 'succeeded' AND r.expires_at <= $1
              AND r.id IS DISTINCT FROM (SELECT n.id FROM backups.runs n WHERE n.status = 'succeeded' AND n.project_id IS NULL
                                         ORDER BY n.finished_at DESC, n.id DESC LIMIT 1)
              AND NOT EXISTS (SELECT 1 FROM backups.restores o WHERE o.status IN ('queued', 'running')
                              AND (o.backup_id = r.id OR o.safety_backup_id = r.id))
            ORDER BY r.expires_at, r.id
            """, connection);
        command.Parameters.Add(BackupsSql.Time(now));
        return await ReadAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes failed rows that finished before <paramref name="before"/>; their files were removed when they failed.</summary>
    public static async Task<int> DeleteFailedAsync(NpgsqlConnection connection, DateTimeOffset before, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM backups.runs WHERE status = 'failed' AND coalesce(finished_at, created_at) < $1", connection);
        command.Parameters.Add(BackupsSql.Time(before));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The ID of every row, whatever its status.</summary>
    public static async Task<HashSet<BackupId>> AllIdsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT id FROM backups.runs", connection);
        var ids = new HashSet<BackupId>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(BackupId.From(reader.GetGuid(0)));
        }

        return ids;
    }

    /// <summary>A project's own <c>project</c> backups that are not queued or running.</summary>
    public static async Task<List<BackupRun>> ProjectBackupsAsync(NpgsqlConnection connection, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM backups.runs WHERE kind = 'project' AND project_id = $1 AND status IN ('succeeded', 'failed') ORDER BY created_at, id", connection);
        command.Parameters.Add(BackupsSql.Uuid(projectId.Value));
        return await ReadAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes one row (its project rows go with it); false when it was already gone.</summary>
    public static async Task<bool> DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BackupId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM backups.runs WHERE id = $1", connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(id.Value));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>The IDs of every run marked running.</summary>
    public static async Task<List<BackupId>> RunningIdsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT id FROM backups.runs WHERE status = 'running'", connection);
        var ids = new List<BackupId>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(BackupId.From(reader.GetGuid(0)));
        }

        return ids;
    }

    /// <summary>Whether any backup run or project restore is queued or running, across the instance.</summary>
    public static async Task<bool> AnyOpenAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM backups.runs WHERE status IN ('queued', 'running'))
                OR EXISTS (SELECT 1 FROM backups.restores WHERE status IN ('queued', 'running'))
            """, connection, transaction);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    /// <summary>The newest instance run with <paramref name="status"/>, or the newest open one when <paramref name="status"/> is null.</summary>
    public static async Task<BackupRun?> NewestInstanceAsync(NpgsqlConnection connection, string? status, CancellationToken cancellationToken)
    {
        var where = status is null ? "status IN ('queued', 'running')" : "status = $1";
        await using var command = new NpgsqlCommand($"""
            SELECT {Columns} FROM backups.runs
             WHERE kind IN ('nightly', 'manual', 'pre_restore', 'pre_upgrade') AND project_id IS NULL AND {where}
             ORDER BY {(status == RunStatuses.Succeeded ? "finished_at DESC," : "")} created_at DESC, id DESC LIMIT 1
            """, connection);
        if (status is not null)
        {
            command.Parameters.Add(BackupsSql.Text(status));
        }

        var runs = await ReadAsync(command, cancellationToken).ConfigureAwait(false);
        return runs.Count == 0 ? null : runs[0];
    }

    /// <summary>The newest open run of any kind, or null.</summary>
    public static async Task<BackupRun?> NewestOpenAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT {Columns} FROM backups.runs WHERE status IN ('queued', 'running') ORDER BY created_at DESC, id DESC LIMIT 1
            """, connection);
        var runs = await ReadAsync(command, cancellationToken).ConfigureAwait(false);
        return runs.Count == 0 ? null : runs[0];
    }

    /// <summary>Instance runs newest first, after the keyset position (<paramref name="after"/>), at most <paramref name="limit"/>.</summary>
    public static async Task<List<BackupRun>> ListInstanceAsync(NpgsqlConnection connection, (DateTimeOffset CreatedAt, Guid Id)? after, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT {Columns} FROM backups.runs
             WHERE kind IN ('nightly', 'manual', 'pre_restore', 'pre_upgrade') AND project_id IS NULL
               AND ($1::timestamptz IS NULL OR (created_at, id) < ($1, $2))
             ORDER BY created_at DESC, id DESC LIMIT $3
            """, connection);
        command.Parameters.Add(BackupsSql.Time(after?.CreatedAt));
        command.Parameters.Add(BackupsSql.Uuid(after?.Id));
        command.Parameters.Add(BackupsSql.Integer(limit));
        return await ReadAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The succeeded runs that hold a project, newest first: its own <c>project</c> and safety backups, and every instance
    /// backup that recorded it.
    /// </summary>
    public static async Task<List<(BackupRun Run, string? Fingerprint)>> ListForProjectAsync(NpgsqlConnection connection, ProjectId projectId,
        (DateTimeOffset CreatedAt, Guid Id)? after, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT {Prefixed("r")}, p.fingerprint FROM backups.runs r
              JOIN backups.run_projects p ON p.run_id = r.id AND p.project_id = $1
             WHERE r.status = 'succeeded' AND (r.project_id IS NULL OR r.project_id = $1)
               AND ($2::timestamptz IS NULL OR (r.created_at, r.id) < ($2, $3))
             ORDER BY r.created_at DESC, r.id DESC LIMIT $4
            """, connection);
        command.Parameters.Add(BackupsSql.Uuid(projectId.Value));
        command.Parameters.Add(BackupsSql.Time(after?.CreatedAt));
        command.Parameters.Add(BackupsSql.Uuid(after?.Id));
        command.Parameters.Add(BackupsSql.Integer(limit));
        var list = new List<(BackupRun, string?)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add((Map(reader), reader.GetString(17)));
        }

        return list;
    }

    /// <summary>One succeeded run that holds a project, with the fingerprint it recorded for it, or null.</summary>
    public static async Task<(BackupRun Run, string Fingerprint)?> FindForProjectAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, ProjectId projectId,
        BackupId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT {Prefixed("r")}, p.fingerprint FROM backups.runs r
              JOIN backups.run_projects p ON p.run_id = r.id AND p.project_id = $1
             WHERE r.id = $2 AND r.status = 'succeeded' AND (r.project_id IS NULL OR r.project_id = $1)
            """, connection, transaction);
        command.Parameters.Add(BackupsSql.Uuid(projectId.Value));
        command.Parameters.Add(BackupsSql.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? (Map(reader), reader.GetString(17)) : null;
    }

    private static string Prefixed(string alias) =>
        string.Join(", ", Columns.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(c => $"{alias}.{c}"));

    private static async Task<List<BackupRun>> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var runs = new List<BackupRun>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            runs.Add(Map(reader));
        }

        return runs;
    }

    private static BackupRun Map(NpgsqlDataReader reader) => new(
        BackupId.From(reader.GetGuid(0)),
        reader.GetString(1),
        reader.IsDBNull(2) ? null : ProjectId.From(reader.GetGuid(2)),
        reader.GetString(3),
        reader.GetString(4),
        reader.IsDBNull(5) ? null : new RequestedBy(reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6)),
        BackupsSql.Timestamp(reader, 7),
        reader.IsDBNull(8) ? null : BackupsSql.Timestamp(reader, 8),
        reader.IsDBNull(9) ? null : BackupsSql.Timestamp(reader, 9),
        reader.IsDBNull(10) ? null : BackupsSql.Timestamp(reader, 10),
        reader.IsDBNull(11) ? null : reader.GetInt64(11),
        reader.IsDBNull(12) ? null : reader.GetInt64(12),
        reader.IsDBNull(13) ? null : reader.GetInt64(13),
        reader.GetString(14),
        reader.IsDBNull(15) ? null : reader.GetString(15),
        reader.IsDBNull(16) ? null : reader.GetString(16));
}
