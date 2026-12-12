using Npgsql;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Functions.Builds;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Events;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Deployments;

/// <summary>A <c>functions.deployments</c> row with its build's runtime, base image, creation time and image.</summary>
internal sealed record DeploymentRow(
    DeploymentId Id,
    ProjectId ProjectId,
    FunctionId FunctionId,
    BuildId BuildId,
    bool Active,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ActivatedAt,
    string Runtime,
    string BaseImage,
    DateTimeOffset BuildCreatedAt,
    string? ImageId)
{
    public FunctionDeployment ToWire(string functionName) => new(Id, functionName, BuildId, Runtime, BaseImage, Active, CreatedAt, ActivatedAt);

    /// <summary>Whether this deployment's build was created after the given build (by <c>created_at</c>, then ID).</summary>
    public bool IsNewerBuildThan(DateTimeOffset createdAt, BuildId buildId) =>
        BuildCreatedAt > createdAt || (BuildCreatedAt == createdAt && BuildId.Value.CompareTo(buildId.Value) > 0);
}

/// <summary>
/// Reads and writes <c>functions.deployments</c> with raw SQL in the caller's transaction (spec 0060). Every change runs
/// under the function's row lock (<c>FOR UPDATE</c>), taken by the caller before the deployment rows are read, so the
/// active deployment and the count cannot move under it.
/// </summary>
internal static class DeploymentStore
{
    private const string Select = """
        SELECT d.id, d.project_id, d.function_id, d.build_id, d.active, d.created_at, d.activated_at, b.runtime, b.base_image, b.created_at, b.image_id
          FROM functions.deployments d JOIN functions.builds b ON b.id = d.build_id
        """;

    public static DeploymentRow Read(NpgsqlDataReader r) => new(
        DeploymentId.From(r.GetGuid(0)), ProjectId.From(r.GetGuid(1)), FunctionId.From(r.GetGuid(2)), BuildId.From(r.GetGuid(3)), r.GetBoolean(4),
        r.GetFieldValue<DateTimeOffset>(5), FunctionsSql.TimeOrNull(r, 6), r.GetString(7), r.GetString(8), r.GetFieldValue<DateTimeOffset>(9),
        FunctionsSql.TextOrNull(r, 10));

    /// <summary>The function's deployment with this ID, or null. A deployment is found only through its function.</summary>
    public static async Task<DeploymentRow?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FunctionId functionId, DeploymentId id,
        CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command($"{Select} WHERE d.id = $1 AND d.function_id = $2", connection, transaction,
            FunctionsSql.Uuid(id.Value), FunctionsSql.Uuid(functionId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>The function's active deployment, or null.</summary>
    public static async Task<DeploymentRow?> FindActiveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FunctionId functionId,
        CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command($"{Select} WHERE d.function_id = $1 AND d.active", connection, transaction, FunctionsSql.Uuid(functionId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>The build's deployment ID, or null.</summary>
    public static async Task<DeploymentId?> OfBuildAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BuildId buildId, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("SELECT id FROM functions.deployments WHERE build_id = $1", connection, transaction, FunctionsSql.Uuid(buildId.Value));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is Guid id ? DeploymentId.From(id) : null;
    }

    /// <summary>How many deployments the function holds.</summary>
    public static async Task<long> CountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FunctionId functionId, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("SELECT count(*) FROM functions.deployments WHERE function_id = $1", connection, transaction,
            FunctionsSql.Uuid(functionId.Value));
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
    }

    /// <summary>One page of the function's deployments, newest first, after the given creation time and ID.</summary>
    public static async Task<List<DeploymentRow>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FunctionId functionId,
        DateTimeOffset? afterCreatedAt, Guid? afterId, int limit, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command($"""
            {Select}
             WHERE d.function_id = $1 AND ($2::timestamptz IS NULL OR (d.created_at, d.id) < ($2::timestamptz, $3::uuid))
             ORDER BY d.created_at DESC, d.id DESC LIMIT $4
            """, connection, transaction, FunctionsSql.Uuid(functionId.Value), FunctionsSql.Time(afterCreatedAt),
            new NpgsqlParameter { Value = afterId is { } id ? id : DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid }, FunctionsSql.Int(limit));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<DeploymentRow>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    /// <summary>
    /// Makes a deployment of a succeeded build, active or not, with its <c>function_deployment.created</c> event (and
    /// <c>function_deployment.activated</c> when active) and their audit rows. The caller holds the function's row lock
    /// and has checked the cap and that the build has no deployment.
    /// </summary>
    public static async Task<DeploymentRow> CreateAsync(DeploymentWriters writers, NpgsqlConnection connection, NpgsqlTransaction transaction,
        OrganizationId? organizationId, string functionName, BuildRow build, bool activate, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (deployment, previous) = await InsertAsync(connection, transaction, build, activate, now, cancellationToken).ConfigureAwait(false);
        await WriteCreatedEventsAsync(writers, connection, transaction, organizationId, functionName, deployment, previous, now, cancellationToken).ConfigureAwait(false);
        return deployment;
    }

    /// <summary>
    /// Inserts a deployment of a succeeded build; when <paramref name="activate"/>, first turns the active one off. Answers
    /// the deployment and the one that was active before. Writes no event: see <see cref="WriteCreatedEventsAsync"/>.
    /// </summary>
    public static async Task<(DeploymentRow Deployment, DeploymentId? Previous)> InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        BuildRow build, bool activate, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var previous = activate ? await FindActiveAsync(connection, transaction, build.FunctionId, cancellationToken).ConfigureAwait(false) : null;
        if (previous is not null)
        {
            await SetActiveAsync(connection, transaction, previous.Id, false, null, cancellationToken).ConfigureAwait(false);
        }

        var deployment = new DeploymentRow(DeploymentId.New(), build.ProjectId, build.FunctionId, build.Id, activate, now, activate ? now : null, build.Runtime,
            build.BaseImage, build.CreatedAt, build.ImageId);
        await using (var insert = FunctionsSql.Command("""
            INSERT INTO functions.deployments (id, project_id, function_id, build_id, active, created_at, activated_at) VALUES ($1, $2, $3, $4, $5, $6, $7)
            """, connection, transaction, FunctionsSql.Uuid(deployment.Id.Value), FunctionsSql.Uuid(build.ProjectId.Value), FunctionsSql.Uuid(build.FunctionId.Value),
            FunctionsSql.Uuid(build.Id.Value), FunctionsSql.Bool(activate), FunctionsSql.Time(now), FunctionsSql.Time(deployment.ActivatedAt)))
        {
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return (deployment, previous?.Id);
    }

    /// <summary>The <c>function_deployment.created</c> event (and <c>function_deployment.activated</c> when active) of a new deployment, with their audit rows.</summary>
    public static async Task WriteCreatedEventsAsync(DeploymentWriters writers, NpgsqlConnection connection, NpgsqlTransaction transaction,
        OrganizationId? organizationId, string functionName, DeploymentRow deployment, DeploymentId? previous, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await writers.Outbox.WriteAsync(connection, transaction, FunctionDeploymentChanged.Created, organizationId, deployment.ProjectId, null,
            new FunctionDeploymentChanged(deployment.Id, deployment.FunctionId, functionName, deployment.BuildId, deployment.Runtime, deployment.Active), now,
            cancellationToken).ConfigureAwait(false);
        await writers.Audit.WriteAsync(connection, transaction, new AuditEntry(FunctionDeploymentChanged.CreatedType, "function_deployment", deployment.Id.ToString(),
            AuditDiff.Of(null, [("function", functionName), ("build_id", deployment.BuildId.ToString()), ("active", deployment.Active)]), organizationId,
            deployment.ProjectId, now), cancellationToken).ConfigureAwait(false);
        if (deployment.Active)
        {
            await WriteActivatedAsync(writers, connection, transaction, organizationId, functionName, deployment, previous, now, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Makes <paramref name="deployment"/> the function's only active one: the old one off, then this one on (two
    /// statements, in that order, so the unique partial index never sees two), with its event and audit row.
    /// </summary>
    public static async Task<DeploymentRow> ActivateAsync(DeploymentWriters writers, NpgsqlConnection connection, NpgsqlTransaction transaction,
        OrganizationId? organizationId, string functionName, DeploymentRow deployment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var previous = await FindActiveAsync(connection, transaction, deployment.FunctionId, cancellationToken).ConfigureAwait(false);
        if (previous is not null)
        {
            await SetActiveAsync(connection, transaction, previous.Id, false, null, cancellationToken).ConfigureAwait(false);
        }

        await SetActiveAsync(connection, transaction, deployment.Id, true, now, cancellationToken).ConfigureAwait(false);
        var active = deployment with { Active = true, ActivatedAt = now };
        await WriteActivatedAsync(writers, connection, transaction, organizationId, functionName, active, previous?.Id, now, cancellationToken).ConfigureAwait(false);
        return active;
    }

    private static async Task SetActiveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, DeploymentId id, bool active, DateTimeOffset? activatedAt,
        CancellationToken cancellationToken)
    {
        await using var update = FunctionsSql.Command(
            active
                ? "UPDATE functions.deployments SET active = true, activated_at = $2 WHERE id = $1"
                : "UPDATE functions.deployments SET active = false WHERE id = $1",
            connection, transaction, [FunctionsSql.Uuid(id.Value), .. active ? [FunctionsSql.Time(activatedAt)] : Array.Empty<NpgsqlParameter>()]);
        await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteActivatedAsync(DeploymentWriters writers, NpgsqlConnection connection, NpgsqlTransaction transaction,
        OrganizationId? organizationId, string functionName, DeploymentRow deployment, DeploymentId? previous, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await writers.Outbox.WriteAsync(connection, transaction, FunctionDeploymentActivated.Definition, organizationId, deployment.ProjectId, null,
            new FunctionDeploymentActivated(deployment.Id, deployment.FunctionId, functionName, deployment.BuildId, previous), now, cancellationToken).ConfigureAwait(false);
        await writers.Audit.WriteAsync(connection, transaction, new AuditEntry(FunctionDeploymentActivated.Type, "function_deployment", deployment.Id.ToString(),
            AuditDiff.Of([("active", false)], [("active", true)]), organizationId, deployment.ProjectId, now), cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>What a deployment change writes through. The caller counts an activation in the metrics after its commit.</summary>
internal sealed record DeploymentWriters(IOutboxWriter Outbox, IAuditWriter Audit);
