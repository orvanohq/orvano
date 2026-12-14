using Npgsql;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.Deployments;

/// <summary>A <c>sites.deployments</c> row.</summary>
internal sealed record DeploymentRow(SiteDeploymentId Id, SiteId SiteId, string ArchiveFormat, int FileCount, long TotalBytes, string? Fallback,
    ActorType ActorType, Guid? ActorId, DateTimeOffset CreatedAt)
{
    public SiteDeployment ToWire(string site, SitesBase? sites, bool production) =>
        new(Id, SiteId, site, sites?.DeploymentUrl(site, Id), production, ArchiveFormat, FileCount, TotalBytes, Fallback, EventActor.From(ActorType, ActorId), CreatedAt);

    public IReadOnlyList<(string Name, object? Value)> Fields() =>
        [("archive_format", ArchiveFormat), ("file_count", FileCount), ("total_bytes", TotalBytes), ("fallback", Fallback)];
}

/// <summary>Reads and writes <c>sites.deployments</c>, <c>deployment_files</c> and <c>blobs</c> with raw SQL in the caller's transaction.</summary>
internal static class DeploymentStore
{
    private const string Select = """
        SELECT d.id, d.site_id, d.archive_format, d.file_count, d.total_bytes, d.fallback, d.actor_type, d.actor_id, d.created_at
          FROM sites.deployments d
        """;

    public static async Task<long> CountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("SELECT count(*) FROM sites.deployments WHERE site_id = $1", connection, transaction, SitesSql.Uuid(siteId.Value));
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
    }

    public static async Task<DeploymentRow?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId, SiteDeploymentId id,
        CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command($"{Select} WHERE d.site_id = $1 AND d.id = $2", connection, transaction,
            SitesSql.Uuid(siteId.Value), SitesSql.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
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
            INSERT INTO sites.deployments (id, project_id, site_id, archive_format, file_count, total_bytes, fallback, actor_type, actor_id, created_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
            """, connection, transaction, SitesSql.Uuid(row.Id.Value), SitesSql.Uuid(projectId.Value), SitesSql.Uuid(row.SiteId.Value),
            SitesSql.Text(row.ArchiveFormat), SitesSql.Int(row.FileCount), SitesSql.Long(row.TotalBytes), SitesSql.Text(row.Fallback),
            SitesSql.Text(row.ActorType.ToName()), SitesSql.UuidOrNull(row.ActorId), SitesSql.Time(row.CreatedAt)))
        {
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var insertFiles = SitesSql.Command("""
            INSERT INTO sites.deployment_files (deployment_id, project_id, path, sha256, size)
            SELECT $1, $2, f.path, f.sha256, f.size FROM unnest($3::text[], $4::bytea[], $5::bigint[]) AS f(path, sha256, size)
            """, connection, transaction, SitesSql.Uuid(row.Id.Value), SitesSql.Uuid(projectId.Value),
            new NpgsqlParameter { Value = files.Select(f => f.Path).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text },
            new NpgsqlParameter { Value = files.Select(f => f.Sha256).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Bytea },
            new NpgsqlParameter { Value = files.Select(f => f.Size).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Bigint }))
        {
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
            ActorTypeNames.FromName(r.GetString(6)), SitesSql.GuidOrNull(r, 7), r.GetFieldValue<DateTimeOffset>(8));
    }
}
