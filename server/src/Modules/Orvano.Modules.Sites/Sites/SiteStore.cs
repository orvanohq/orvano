using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Sites;

/// <summary>A site (spec 0076, AC-3): a name, its two environments and its production pointers.</summary>
/// <param name="Id">The site.</param>
/// <param name="Name">Its name, unique on the instance and its host label; it never changes.</param>
/// <param name="Url">Its production address, or null when the instance has no sites domain (Sites:BaseUrl).</param>
/// <param name="ProductionDeploymentId">The deployment its production address serves, or null.</param>
/// <param name="PreviousProductionDeploymentId">The deployment a rollback returns to, or null.</param>
/// <param name="EnvProduction">The variables pages read at the production address.</param>
/// <param name="EnvPreview">The variables pages read at preview addresses.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When its environments, framework or pointers last changed.</param>
/// <param name="Framework">How its next uploads are treated: <c>static</c> files, or a <c>nextjs</c> source built and run on the server.</param>
/// <param name="EnvWithheld">
/// True when the caller is an agent (spec 0090, AC-19): the env maps then carry every name with an empty value, since an
/// agent never reads a site's environment values. False for every other caller.
/// </param>
internal sealed record Site(
    SiteId Id,
    string Name,
    string? Url,
    SiteDeploymentId? ProductionDeploymentId,
    SiteDeploymentId? PreviousProductionDeploymentId,
    SiteEnvVars EnvProduction,
    SiteEnvVars EnvPreview,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string Framework,
    bool EnvWithheld);

/// <summary>The parsed <c>Sites:BaseUrl</c>, or null when it is empty.</summary>
internal sealed class SiteAddresses(IOptions<SitesOptions> options)
{
    private readonly Lazy<SitesBase?> _base = new(() =>
        string.IsNullOrEmpty(options.Value.BaseUrl) ? null : SitesBase.TryParse(options.Value.BaseUrl, out var sites, out _) ? sites : null);

    public SitesBase? Base => _base.Value;
}

/// <summary>A <c>sites.sites</c> row.</summary>
internal sealed record SiteRow(SiteId Id, ProjectId ProjectId, string Name, SiteDeploymentId? Production, SiteDeploymentId? Previous,
    IReadOnlyDictionary<string, string> EnvProduction, IReadOnlyDictionary<string, string> EnvPreview, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    string Framework)
{
    /// <summary>
    /// The answer for a caller: the one place a site's env values leave Orvano (spec 0090, AC-19). For an agent every value
    /// is replaced by an empty string and <c>env_withheld</c> is true.
    /// </summary>
    public Site ToWire(SitesBase? sites, bool forAgent) =>
        new(Id, Name, sites?.SiteUrl(Name), Production, Previous, new SiteEnvVars(Withhold(EnvProduction, forAgent)), new SiteEnvVars(Withhold(EnvPreview, forAgent)),
            CreatedAt, UpdatedAt, Framework, forAgent);

    private static IReadOnlyDictionary<string, string> Withhold(IReadOnlyDictionary<string, string> env, bool forAgent) =>
        forAgent ? new SortedDictionary<string, string>(env.Keys.ToDictionary(k => k, _ => ""), StringComparer.Ordinal) : env;

    /// <summary>The audited fields: environments as names only.</summary>
    public IReadOnlyList<(string Name, object? Value)> Fields() =>
        [("name", Name), ("env_production", SiteEnv.Names(EnvProduction)), ("env_preview", SiteEnv.Names(EnvPreview)), ("framework", Framework)];

    /// <summary>The audited pointer fields of a promote or rollback.</summary>
    public IReadOnlyList<(string Name, object? Value)> Pointers() =>
        [("production_deployment_id", Production?.ToString()), ("previous_production_deployment_id", Previous?.ToString())];

    public SiteChanged Changed() => new(Id, Name, SiteEnv.Names(EnvProduction), SiteEnv.Names(EnvPreview), Framework);

    public SitePointersMoved Moved() => new(Id, Name, Production, Previous);
}

/// <summary>Reads <c>sites.sites</c> with raw SQL in the caller's transaction.</summary>
internal static class SiteStore
{
    private const string Select = """
        SELECT s.id, s.project_id, s.name, s.production_deployment_id, s.previous_production_deployment_id, s.env_production::text, s.env_preview::text,
               s.created_at, s.updated_at, s.framework
          FROM sites.sites s
        """;

    /// <summary>The site by name in the project, or null; a malformed name simply misses.</summary>
    public static async Task<SiteRow?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string name,
        CancellationToken cancellationToken, string lockClause = "")
    {
        if (!SiteNames.IsValid(name))
        {
            return null;
        }

        await using var command = SitesSql.Command($"{Select} WHERE s.project_id = $1 AND s.name = $2 {lockClause}", connection, transaction,
            SitesSql.Uuid(projectId.Value), SitesSql.Text(name));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>The site by ID in the project, or null.</summary>
    public static async Task<SiteRow?> FindByIdAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, SiteId id,
        CancellationToken cancellationToken, string lockClause = "")
    {
        await using var command = SitesSql.Command($"{Select} WHERE s.project_id = $1 AND s.id = $2 {lockClause}", connection, transaction,
            SitesSql.Uuid(projectId.Value), SitesSql.Uuid(id.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>One page of the project's sites by name then ID, after the given name.</summary>
    public static async Task<List<SiteRow>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string? afterName,
        Guid? afterId, int limit, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command($"""
            {Select}
             WHERE s.project_id = $1 AND ($2::text IS NULL OR (s.name COLLATE "C", s.id) > ($2::text COLLATE "C", $3::uuid))
             ORDER BY s.name COLLATE "C", s.id LIMIT $4
            """, connection, transaction, SitesSql.Uuid(projectId.Value), SitesSql.Text(afterName), SitesSql.UuidOrNull(afterId), SitesSql.Int(limit));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<SiteRow>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    private static SiteRow Read(NpgsqlDataReader r) => new(
        SiteId.From(r.GetGuid(0)), ProjectId.From(r.GetGuid(1)), r.GetString(2),
        SitesSql.GuidOrNull(r, 3) is { } production ? SiteDeploymentId.From(production) : null,
        SitesSql.GuidOrNull(r, 4) is { } previous ? SiteDeploymentId.From(previous) : null,
        SiteEnv.FromJson(r.GetString(5)), SiteEnv.FromJson(r.GetString(6)), r.GetFieldValue<DateTimeOffset>(7), r.GetFieldValue<DateTimeOffset>(8),
        r.GetString(9));
}
