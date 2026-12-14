using System.Text.Json.Serialization;
using Npgsql;
using Orvano.Modules.Sites.Persistence;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Domains;

/// <summary>A custom domain (spec 0083, AC-4).</summary>
/// <param name="Id">The domain.</param>
/// <param name="Name">The name in its ASCII form, such as <c>shop.example.com</c>.</param>
/// <param name="Url">Its address, <c>https://&lt;domain&gt;</c>, whatever its status.</param>
/// <param name="Status"><c>pending</c> until its TXT record is found, then <c>verified</c>.</param>
/// <param name="Active">Whether it routes now: verified and attached to a site or a function.</param>
/// <param name="Target">What it routes to, or null when it is detached.</param>
/// <param name="Verification">The TXT record that proves ownership and the last check.</param>
/// <param name="Routing">The records that point the name at this server; create one: the <c>CNAME</c> for a name below an apex, or the <c>A</c> and <c>AAAA</c> records for an apex.</param>
/// <param name="VerifiedAt">When it was last verified, or null.</param>
/// <param name="CreatedAt">When it was added.</param>
/// <param name="UpdatedAt">When its status or target last changed.</param>
internal sealed record Domain(
    DomainId Id,
    [property: JsonPropertyName("domain")] string Name,
    string Url,
    string Status,
    bool Active,
    DomainTarget? Target,
    DomainVerification Verification,
    IReadOnlyList<RoutingRecord> Routing,
    DateTimeOffset? VerifiedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>What a domain routes to.</summary>
/// <param name="Kind"><c>site</c> or <c>function</c>.</param>
/// <param name="Site">The site's name, for a site.</param>
/// <param name="DeploymentId">The pinned deployment of the site, or null for its production deployment.</param>
/// <param name="Function">The function's name, for a function.</param>
internal sealed record DomainTarget(string Kind, string? Site, SiteDeploymentId? DeploymentId, string? Function);

/// <summary>The ownership record and the last check of it.</summary>
/// <param name="RecordName">The name of the TXT record to create: <c>_orvano-challenge.&lt;domain&gt;</c>.</param>
/// <param name="RecordType">Always <c>TXT</c>.</param>
/// <param name="RecordValue">The value of the TXT record: <c>orvano-verify=&lt;token&gt;</c>.</param>
/// <param name="CheckedAt">When the record was last checked, or null.</param>
/// <param name="Result">The last check's result: <c>verified</c>, <c>record_missing</c>, <c>dns_error</c> or <c>held_elsewhere</c>; null before any check.</param>
/// <param name="FailingSince">Since when a verified domain's record has been missing, or null.</param>
/// <param name="NextCheckAt">When Orvano checks it again by itself, or null when only a verify will.</param>
internal sealed record DomainVerification(string RecordName, string RecordType, string RecordValue, DateTimeOffset? CheckedAt, string? Result,
    DateTimeOffset? FailingSince, DateTimeOffset? NextCheckAt);

/// <summary>A DNS record that points a domain at this server.</summary>
/// <param name="RecordType"><c>CNAME</c>, <c>A</c> or <c>AAAA</c>.</param>
/// <param name="RecordValue">The host name or address it holds.</param>
internal sealed record RoutingRecord(string RecordType, string RecordValue);

/// <summary>What a new domain or a target change names (AC-3): exactly one of a site, a site with a deployment, or a function.</summary>
internal sealed class DomainTargetRequest
{
    /// <summary>The project's site to serve, by name.</summary>
    public string? Site { get; init; }

    /// <summary>One deployment of that site to pin the domain to (<c>sdp_</c>); omit for the site's production deployment.</summary>
    public SiteDeploymentId? DeploymentId { get; init; }

    /// <summary>The project's function to call, by name.</summary>
    public string? Function { get; init; }
}

/// <summary>A <c>sites.domains</c> row with its site's name.</summary>
internal sealed record DomainRow(DomainId Id, ProjectId ProjectId, string Name, string Status, string Token, SiteId? SiteId, string? SiteName,
    SiteDeploymentId? DeploymentId, FunctionId? FunctionId, DateTimeOffset PendingSince, DateTimeOffset? VerifiedAt, DateTimeOffset? CheckedAt,
    DateTimeOffset? FailingSince, DateTimeOffset? NextCheckAt, string? CheckResult, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public const string Pending = "pending";

    public const string Verified = "verified";

    public bool IsVerified => Status == Verified;

    public bool Active => IsVerified && (SiteId is not null || FunctionId is not null);

    public Domain ToWire(IReadOnlyList<RoutingRecord> routing, string? functionName)
    {
        DomainTarget? target = SiteId is not null ? new DomainTarget("site", SiteName, DeploymentId, null)
            : FunctionId is not null ? new DomainTarget("function", null, null, functionName)
            : null;
        return new Domain(Id, Name, "https://" + Name, Status, Active, target,
            new DomainVerification(DomainTokens.RecordName(Name), "TXT", DomainTokens.RecordValue(Token), CheckedAt, CheckResult, FailingSince, NextCheckAt),
            routing, VerifiedAt, CreatedAt, UpdatedAt);
    }

    /// <summary>The event payload: IDs only, never the token.</summary>
    public DomainChanged Changed(string? reason = null) => new(Id, Name, Status, SiteId, DeploymentId, FunctionId, reason);

    /// <summary>The audited fields: the status and the target as IDs.</summary>
    public IReadOnlyList<(string Name, object? Value)> Fields() =>
    [
        ("domain", Name), ("status", Status), ("site_id", SiteId?.ToString()), ("deployment_id", DeploymentId?.ToString()),
        ("function_id", FunctionId?.ToString()),
    ];
}

/// <summary>Reads and writes <c>sites.domains</c> with raw SQL in the caller's transaction, under the project wall.</summary>
internal static class DomainStore
{
    private const string Select = """
        SELECT d.id, d.project_id, d.domain, d.status, d.verification_token, d.site_id, s.name, d.deployment_id, d.function_id, d.pending_since,
               d.verified_at, d.checked_at, d.failing_since, d.next_check_at, d.check_result, d.created_at, d.updated_at
          FROM sites.domains d
          LEFT JOIN sites.sites s ON s.id = d.site_id
        """;

    public static async Task<DomainRow?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string name,
        CancellationToken cancellationToken, string lockClause = "")
    {
        var locking = lockClause.Length == 0 ? "" : $"{lockClause} OF d";
        await using var command = SitesSql.Command($"{Select} WHERE d.project_id = $1 AND d.domain = $2 {locking}", connection, transaction,
            SitesSql.Uuid(projectId.Value), SitesSql.Text(name));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    public static async Task<DomainRow?> FindByIdAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DomainId id,
        CancellationToken cancellationToken, string lockClause = "")
    {
        var locking = lockClause.Length == 0 ? "" : $"{lockClause} OF d";
        await using var command = SitesSql.Command($"{Select} WHERE d.project_id = $1 AND d.id = $2 {locking}", connection, transaction,
            SitesSql.Uuid(projectId.Value), SitesSql.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    public static async Task<List<DomainRow>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string? afterName,
        Guid? afterId, int limit, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command($"""
            {Select}
             WHERE d.project_id = $1 AND ($2::text IS NULL OR (d.domain COLLATE "C", d.id) > ($2::text COLLATE "C", $3::uuid))
             ORDER BY d.domain COLLATE "C", d.id LIMIT $4
            """, connection, transaction, SitesSql.Uuid(projectId.Value), SitesSql.Text(afterName), SitesSql.UuidOrNull(afterId), SitesSql.Int(limit));
        return await ReadAllAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Every domain of a site, locked, for the site delete's detach (AC-12).</summary>
    public static async Task<List<DomainRow>> OfSiteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, SiteId siteId,
        CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command($"{Select} WHERE d.project_id = $1 AND d.site_id = $2 ORDER BY d.id FOR UPDATE OF d", connection,
            transaction, SitesSql.Uuid(projectId.Value), SitesSql.Uuid(siteId.Value));
        return await ReadAllAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Every domain of a function, locked, for the function delete's detach (AC-12).</summary>
    public static async Task<List<DomainRow>> OfFunctionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        FunctionId functionId, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command($"{Select} WHERE d.project_id = $1 AND d.function_id = $2 ORDER BY d.id FOR UPDATE OF d", connection,
            transaction, SitesSql.Uuid(projectId.Value), SitesSql.Uuid(functionId.Value));
        return await ReadAllAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<long> CountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("SELECT count(*) FROM sites.domains WHERE project_id = $1", connection, transaction,
            SitesSql.Uuid(projectId.Value));
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
    }

    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, DomainRow row, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("""
            INSERT INTO sites.domains (id, project_id, domain, status, verification_token, site_id, deployment_id, function_id, pending_since, next_check_at,
                                       created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $11)
            """, connection, transaction, SitesSql.Uuid(row.Id.Value), SitesSql.Uuid(row.ProjectId.Value), SitesSql.Text(row.Name), SitesSql.Text(row.Status),
            SitesSql.Text(row.Token), SitesSql.UuidOrNull(row.SiteId?.Value), SitesSql.UuidOrNull(row.DeploymentId?.Value), SitesSql.UuidOrNull(row.FunctionId?.Value),
            SitesSql.Time(row.PendingSince), SitesSql.TimeOrNull(row.NextCheckAt), SitesSql.Time(row.CreatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes the target columns and <c>updated_at</c>.</summary>
    public static async Task SetTargetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, DomainRow row, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("UPDATE sites.domains SET site_id = $2, deployment_id = $3, function_id = $4, updated_at = $5 WHERE id = $1",
            connection, transaction, SitesSql.Uuid(row.Id.Value), SitesSql.UuidOrNull(row.SiteId?.Value), SitesSql.UuidOrNull(row.DeploymentId?.Value),
            SitesSql.UuidOrNull(row.FunctionId?.Value), SitesSql.Time(row.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes the status and check columns (a status change also writes <c>updated_at</c>).</summary>
    public static async Task SetCheckAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, DomainRow row, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("""
            UPDATE sites.domains
               SET status = $2, pending_since = $3, verified_at = $4, checked_at = $5, failing_since = $6, next_check_at = $7, check_result = $8, updated_at = $9
             WHERE id = $1
            """, connection, transaction, SitesSql.Uuid(row.Id.Value), SitesSql.Text(row.Status), SitesSql.Time(row.PendingSince),
            SitesSql.TimeOrNull(row.VerifiedAt), SitesSql.TimeOrNull(row.CheckedAt), SitesSql.TimeOrNull(row.FailingSince), SitesSql.TimeOrNull(row.NextCheckAt),
            SitesSql.Text(row.CheckResult), SitesSql.Time(row.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, DomainId id, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("DELETE FROM sites.domains WHERE id = $1", connection, transaction, SitesSql.Uuid(id.Value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<DomainRow>> ReadAllAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using (command)
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var rows = new List<DomainRow>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(Read(reader));
            }

            return rows;
        }
    }

    private static DomainRow Read(NpgsqlDataReader r) => new(
        DomainId.From(r.GetGuid(0)), ProjectId.From(r.GetGuid(1)), r.GetString(2), r.GetString(3), r.GetString(4),
        SitesSql.GuidOrNull(r, 5) is { } site ? SiteId.From(site) : null, SitesSql.TextOrNull(r, 6),
        SitesSql.GuidOrNull(r, 7) is { } deployment ? SiteDeploymentId.From(deployment) : null,
        SitesSql.GuidOrNull(r, 8) is { } function ? FunctionId.From(function) : null,
        r.GetFieldValue<DateTimeOffset>(9), TimeOrNull(r, 10), TimeOrNull(r, 11), TimeOrNull(r, 12), TimeOrNull(r, 13), SitesSql.TextOrNull(r, 14),
        r.GetFieldValue<DateTimeOffset>(15), r.GetFieldValue<DateTimeOffset>(16));

    private static DateTimeOffset? TimeOrNull(NpgsqlDataReader r, int ordinal) => r.IsDBNull(ordinal) ? null : r.GetFieldValue<DateTimeOffset>(ordinal);
}
