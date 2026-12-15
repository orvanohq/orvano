using Npgsql;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.Deployments;

/// <summary>A <c>sites.deployments</c> row; spec 0082 adds the kind and the build fields.</summary>
internal sealed record DeploymentRow(SiteDeploymentId Id, SiteId SiteId, string ArchiveFormat, int FileCount, long TotalBytes, string? Fallback,
    ActorType ActorType, Guid? ActorId, DateTimeOffset CreatedAt)
{
    public ProjectId ProjectId { get; init; }

    public string Kind { get; init; } = SiteFrameworks.StaticName;

    public string Status { get; init; } = SiteDeploymentStates.Ready;

    public string? FailureReason { get; init; }

    public long? ExitCode { get; init; }

    public string? ImageId { get; init; }

    public string? BaseImage { get; init; }

    public string? BaseImageId { get; init; }

    public string? SourceSha256 { get; init; }

    public int LogLines { get; init; }

    public long LogBytes { get; init; }

    public bool LogTruncated { get; init; }

    public bool PromoteOnReady { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary><c>upload</c> or <c>github</c> (spec 0087).</summary>
    public string Source { get; init; } = SiteDeploymentSources.Upload;

    /// <summary>Where a deployment from GitHub took its source, or null.</summary>
    public SiteDeploymentGit? Git { get; init; }

    /// <summary>GitHub's repository ID of a deployment from GitHub, or null.</summary>
    public long? GitRepositoryId { get; init; }

    /// <summary>When it first went to production, or null (spec 0087, AC-16).</summary>
    public DateTimeOffset? PromotedAt { get; init; }

    public bool IsNextJs => Kind == SiteFrameworks.NextJsName;

    /// <summary>Whether its build may still change: <c>queued</c> or <c>building</c>.</summary>
    public bool IsActive => Status is SiteDeploymentStates.Queued or SiteDeploymentStates.Building;

    public SiteDeployment ToWire(string site, SitesBase? sites, bool production) =>
        new(Id, SiteId, site, sites?.DeploymentUrl(site, Id), production, ArchiveFormat, FileCount, TotalBytes, Fallback, EventActor.From(ActorType, ActorId), CreatedAt,
            Kind, Status, FailureReason is null ? null : new SiteDeploymentFailure(FailureReason, ExitCode), PromoteOnReady, StartedAt,
            FinishedAt ?? (IsNextJs ? null : CreatedAt), LogLines, LogTruncated, Source, Git);

    public IReadOnlyList<(string Name, object? Value)> Fields() =>
        [("archive_format", ArchiveFormat), ("file_count", FileCount), ("total_bytes", TotalBytes), ("fallback", Fallback), ("kind", Kind), ("status", Status),
            ("promote_on_ready", PromoteOnReady), ("source", Source), ("git_branch", Git?.Branch), ("git_commit", Git?.Commit), ("git_target", Git?.Target)];

    public SiteDeploymentCreated Created(string site) => new(Id, SiteId, site, ArchiveFormat, FileCount, TotalBytes, Fallback, Kind, Status, Source, Git?.Commit);

    /// <summary>The build event payload: <c>duration_ms</c> from the start to the end, when both are known.</summary>
    public SiteDeploymentBuildChanged BuildChanged(string site) => new(SiteId, site, Id, Kind, Status, FailureReason, ExitCode,
        StartedAt is { } start && FinishedAt is { } end ? (long)(end - start).TotalMilliseconds : null, Source, Git?.Commit);
}

/// <summary>Reads and writes <c>sites.deployments</c>, <c>deployment_files</c> and <c>blobs</c> with raw SQL in the caller's transaction.</summary>
internal static class DeploymentStore
{
    private const string Select = """
        SELECT d.id, d.site_id, d.archive_format, d.file_count, d.total_bytes, d.fallback, d.actor_type, d.actor_id, d.created_at,
               d.project_id, d.kind, d.status, d.failure_reason, d.exit_code, d.image_id, d.base_image, d.base_image_id, d.source_sha256,
               d.log_lines, d.log_bytes, d.log_truncated, d.promote_on_ready, d.started_at, d.finished_at,
               d.source, d.git_repository, d.git_repository_id, d.git_branch, d.git_commit, d.git_pushed_at, d.git_target, d.promoted_at
          FROM sites.deployments d
        """;

    public static async Task<long> CountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("SELECT count(*) FROM sites.deployments WHERE site_id = $1", connection, transaction, SitesSql.Uuid(siteId.Value));
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
    }

    public static async Task<DeploymentRow?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId, SiteDeploymentId id,
        CancellationToken cancellationToken, string lockClause = "")
    {
        await using var command = SitesSql.Command($"{Select} WHERE d.site_id = $1 AND d.id = $2 {lockClause}", connection, transaction,
            SitesSql.Uuid(siteId.Value), SitesSql.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>The first deployment matching <paramref name="tail"/> (a <c>WHERE</c> clause on <c>d</c>, with its order and limit), or null.</summary>
    public static async Task<DeploymentRow?> FindFirstAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string tail, CancellationToken cancellationToken,
        params NpgsqlParameter[] parameters)
    {
        await using var command = SitesSql.Command($"{Select} {tail}", connection, transaction, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>The deployment by ID in the project, whatever its site, or null.</summary>
    public static async Task<DeploymentRow?> FindInProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        SiteDeploymentId id, CancellationToken cancellationToken, string lockClause = "")
    {
        await using var command = SitesSql.Command($"{Select} WHERE d.project_id = $1 AND d.id = $2 {lockClause}", connection, transaction,
            SitesSql.Uuid(projectId.Value), SitesSql.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>The project's <c>queued</c> and <c>building</c> deployments, or only the <c>building</c> ones.</summary>
    public static async Task<long> CountActiveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, bool buildingOnly,
        CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command(buildingOnly
            ? "SELECT count(*) FROM sites.deployments WHERE project_id = $1 AND status = 'building'"
            : "SELECT count(*) FROM sites.deployments WHERE project_id = $1 AND status IN ('queued', 'building')",
            connection, transaction, SitesSql.Uuid(projectId.Value));
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
    }

    /// <summary>One page of a site's deployments, newest first, after the given time and ID.</summary>
    public static async Task<List<DeploymentRow>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId, DateTimeOffset? afterTime,
        Guid? afterId, int limit, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command($"""
            {Select}
             WHERE d.site_id = $1 AND ($2::timestamptz IS NULL OR (d.created_at, d.id) < ($2::timestamptz, $3::uuid))
             ORDER BY d.created_at DESC, d.id DESC LIMIT $4
            """, connection, transaction, SitesSql.Uuid(siteId.Value),
            new NpgsqlParameter { Value = afterTime is { } t ? t : DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz },
            SitesSql.UuidOrNull(afterId), SitesSql.Int(limit));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<DeploymentRow>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    /// <summary>The site's stored blob digests in lowercase hex.</summary>
    public static async Task<HashSet<string>> BlobsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("SELECT sha256 FROM sites.blobs WHERE site_id = $1", connection, transaction, SitesSql.Uuid(siteId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var blobs = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            blobs.Add(Convert.ToHexStringLower(reader.GetFieldValue<byte[]>(0)));
        }

        return blobs;
    }

    /// <summary>The project's stored blob bytes and deployment file rows.</summary>
    public static async Task<(long Bytes, long FileRows)> UsageAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("""
            SELECT (SELECT coalesce(sum(size), 0)::bigint FROM sites.blobs WHERE project_id = $1),
                   (SELECT coalesce(sum(file_count), 0)::bigint FROM sites.deployments WHERE project_id = $1)
            """, connection, transaction, SitesSql.Uuid(projectId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>Inserts the deployment, its file list and the site's new blobs.</summary>
    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DeploymentRow row,
        IReadOnlyList<ArchiveFile> files, IReadOnlyList<(byte[] Sha256, long Size)> newBlobs, CancellationToken cancellationToken)
    {
        await using (var insert = SitesSql.Command("""
            INSERT INTO sites.deployments (id, project_id, site_id, archive_format, file_count, total_bytes, fallback, actor_type, actor_id, created_at,
                                           kind, status, base_image, source_sha256, promote_on_ready, failure_reason, finished_at,
                                           source, git_repository, git_repository_id, git_branch, git_commit, git_pushed_at, git_target)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21, $22, $23, $24)
            """, connection, transaction, SitesSql.Uuid(row.Id.Value), SitesSql.Uuid(projectId.Value), SitesSql.Uuid(row.SiteId.Value),
            SitesSql.Text(row.ArchiveFormat), SitesSql.Int(row.FileCount), SitesSql.Long(row.TotalBytes), SitesSql.Text(row.Fallback),
            SitesSql.Text(row.ActorType.ToName()), SitesSql.UuidOrNull(row.ActorId), SitesSql.Time(row.CreatedAt), SitesSql.Text(row.Kind),
            SitesSql.Text(row.Status), SitesSql.Text(row.BaseImage), SitesSql.Text(row.SourceSha256), SitesSql.Bool(row.PromoteOnReady),
            SitesSql.Text(row.FailureReason), SitesSql.TimeOrNull(row.FinishedAt), SitesSql.Text(row.Source), SitesSql.Text(row.Git?.Repository),
            SitesSql.LongOrNull(row.GitRepositoryId), SitesSql.Text(row.Git?.Branch), SitesSql.Text(row.Git?.Commit), SitesSql.TimeOrNull(row.Git?.PushedAt),
            SitesSql.Text(row.Git?.Target)))
        {
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (files.Count > 0)
        {
            await using var insertFiles = SitesSql.Command("""
                INSERT INTO sites.deployment_files (deployment_id, project_id, path, sha256, size)
                SELECT $1, $2, f.path, f.sha256, f.size FROM unnest($3::text[], $4::bytea[], $5::bigint[]) AS f(path, sha256, size)
                """, connection, transaction, SitesSql.Uuid(row.Id.Value), SitesSql.Uuid(projectId.Value),
                new NpgsqlParameter { Value = files.Select(f => f.Path).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text },
                new NpgsqlParameter { Value = files.Select(f => f.Sha256).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Bytea },
                new NpgsqlParameter { Value = files.Select(f => f.Size).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Bigint });
            await insertFiles.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (newBlobs.Count > 0)
        {
            await using var insertBlobs = SitesSql.Command("""
                INSERT INTO sites.blobs (site_id, project_id, sha256, size, created_at)
                SELECT $1, $2, b.sha256, b.size, $5 FROM unnest($3::bytea[], $4::bigint[]) AS b(sha256, size)
                ON CONFLICT (site_id, sha256) DO NOTHING
                """, connection, transaction, SitesSql.Uuid(row.SiteId.Value), SitesSql.Uuid(projectId.Value),
                new NpgsqlParameter { Value = newBlobs.Select(b => b.Sha256).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Bytea },
                new NpgsqlParameter { Value = newBlobs.Select(b => b.Size).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Bigint },
                SitesSql.Time(row.CreatedAt));
            await insertBlobs.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static DeploymentRow Read(NpgsqlDataReader r)
    {
        return new(SiteDeploymentId.From(r.GetGuid(0)), SiteId.From(r.GetGuid(1)), r.GetString(2), r.GetInt32(3), r.GetInt64(4), SitesSql.TextOrNull(r, 5),
            ActorTypeNames.FromName(r.GetString(6)), SitesSql.GuidOrNull(r, 7), r.GetFieldValue<DateTimeOffset>(8))
        {
            ProjectId = ProjectId.From(r.GetGuid(9)),
            Kind = r.GetString(10),
            Status = r.GetString(11),
            FailureReason = SitesSql.TextOrNull(r, 12),
            ExitCode = r.IsDBNull(13) ? null : r.GetInt64(13),
            ImageId = SitesSql.TextOrNull(r, 14),
            BaseImage = SitesSql.TextOrNull(r, 15),
            BaseImageId = SitesSql.TextOrNull(r, 16),
            SourceSha256 = SitesSql.TextOrNull(r, 17),
            LogLines = r.GetInt32(18),
            LogBytes = r.GetInt64(19),
            LogTruncated = r.GetBoolean(20),
            PromoteOnReady = r.GetBoolean(21),
            StartedAt = r.IsDBNull(22) ? null : r.GetFieldValue<DateTimeOffset>(22),
            FinishedAt = r.IsDBNull(23) ? null : r.GetFieldValue<DateTimeOffset>(23),
            Source = r.GetString(24),
            Git = r.IsDBNull(25) ? null
                : new SiteDeploymentGit(r.GetString(25), r.GetString(27), r.GetString(28), r.GetFieldValue<DateTimeOffset>(29), r.GetString(30)),
            GitRepositoryId = r.IsDBNull(26) ? null : r.GetInt64(26),
            PromotedAt = r.IsDBNull(31) ? null : r.GetFieldValue<DateTimeOffset>(31),
        };
    }
}
