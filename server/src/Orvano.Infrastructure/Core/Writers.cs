using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Events;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Core;

/// <summary>
/// Writes a domain event into <c>core.outbox_events</c> inside the caller's open transaction, so the event commits or
/// rolls back with the change it describes. The actor comes from <see cref="ITenantContext"/>.
/// </summary>
public interface IOutboxWriter
{
    /// <summary>
    /// Inserts one event. Throws <see cref="InvalidOperationException"/> without the caller's open transaction, or for a
    /// definition that was not registered with <c>AddEvents</c>.
    /// </summary>
    /// <param name="connection">The caller's connection.</param>
    /// <param name="transaction">The caller's open transaction on that connection.</param>
    /// <param name="definition">The event's registered definition, such as <c>ProjectCreated.Definition</c>.</param>
    /// <param name="organizationId">The organization the event belongs to, when any.</param>
    /// <param name="projectId">The project the event belongs to, when any.</param>
    /// <param name="resource">
    /// What the event is about, such as a table name, when the definition declares a resource noun; else
    /// <see langword="null"/>. Throws <see cref="ArgumentException"/> when it does not match the definition or breaks
    /// the grammar <c>^[a-z0-9_-]{1,63}$</c> (spec 0008).
    /// </param>
    /// <param name="payload">The payload, a type from <c>Orvano.Wire/Events</c>. Never a secret.</param>
    /// <param name="occurredAt">When the change happened: the caller's one <see cref="TimeProvider"/> read for this change, so the event, the audit row and the changed rows carry the same time.</param>
    /// <param name="cancellationToken">Cancels the insert.</param>
    Task WriteAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, EventDefinition<T> definition, OrganizationId? organizationId, ProjectId? projectId, string? resource, T payload, DateTimeOffset occurredAt, CancellationToken cancellationToken);

    /// <summary>
    /// Inserts one outbox row per item, in item order, one statement per 500 rows (spec 0032, a bulk insert). Each item
    /// follows the rules of <see cref="WriteAsync{T}"/>. With <paramref name="anonymous"/> the rows record the actor
    /// <c>anonymous</c> with no ID (a guest's write) and the tenant context's actor is not read.
    /// </summary>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="transaction">The caller's open transaction on that connection.</param>
    /// <param name="definition">The event's registered definition.</param>
    /// <param name="organizationId">The organization every event belongs to, when any.</param>
    /// <param name="projectId">The project every event belongs to, when any.</param>
    /// <param name="items">Each event's resource and payload.</param>
    /// <param name="occurredAt">When the change happened, the same for every row.</param>
    /// <param name="anonymous">Whether the actor is a guest.</param>
    /// <param name="cancellationToken">Cancels the inserts.</param>
    Task WriteManyAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, EventDefinition<T> definition, OrganizationId? organizationId, ProjectId? projectId,
        IReadOnlyList<(string? Resource, T Payload)> items, DateTimeOffset occurredAt, bool anonymous, CancellationToken cancellationToken);
}

/// <summary>
/// One audit row. The actor, IP and request ID come from <see cref="ITenantContext"/>, except for an
/// <paramref name="Anonymous"/> row.
/// </summary>
/// <param name="Action">The same string as the event type: 2 or 3 lowercase snake_case parts joined by dots.</param>
/// <param name="TargetType">What was changed, such as <c>project</c>.</param>
/// <param name="TargetId">The target's prefixed ID or name, when any.</param>
/// <param name="Diff"><c>{"before": ..., "after": ...}</c> with changed fields only. Never a secret.</param>
/// <param name="OrganizationId">The organization, when any.</param>
/// <param name="ProjectId">The project, when any.</param>
/// <param name="OccurredAt">When the change happened: the caller's one <see cref="TimeProvider"/> read for this change.</param>
/// <param name="Anonymous">
/// The row records a caller nobody has identified, such as a failed sign in (spec 0010): its actor type is the literal
/// <c>anonymous</c>, with no actor ID or name, and the tenant context's actor is not read. A guest's row write (spec 0032)
/// is one such row, and its event carries the actor type <c>anonymous</c> too.
/// </param>
public sealed record AuditEntry(string Action, string TargetType, string? TargetId, JsonElement? Diff, OrganizationId? OrganizationId, ProjectId? ProjectId, DateTimeOffset OccurredAt, bool Anonymous = false);

/// <summary>Writes an audit row into <c>core.audit_events</c> inside the caller's open transaction.</summary>
public interface IAuditWriter
{
    /// <summary>Inserts one row. Throws <see cref="InvalidOperationException"/> without the caller's open transaction.</summary>
    Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AuditEntry entry, CancellationToken cancellationToken);

    /// <summary>Inserts one row per entry, one statement per 500 rows (spec 0032, a bulk insert).</summary>
    Task WriteManyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<AuditEntry> entries, CancellationToken cancellationToken);
}

internal static class WriterGuard
{
    public static void RequireOpenTransaction(NpgsqlConnection connection, NpgsqlTransaction? transaction)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (transaction?.Connection is null || !ReferenceEquals(transaction.Connection, connection))
        {
            throw new InvalidOperationException("The writer needs the caller's open transaction on the same connection, so its row commits or rolls back with the change.");
        }
    }

    public static void RequireName(string value, string parameter)
    {
        if (!EventDefinition.IsValidType(value))
        {
            throw new ArgumentException("Use 2 or 3 lowercase snake_case parts joined by dots, such as project.created.", parameter);
        }
    }

    public static NpgsqlParameter Uuid(Guid? value) => new() { Value = value is { } v ? v : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid };

    public static NpgsqlParameter Text(string? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text };

    public static NpgsqlParameter Jsonb(string? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Jsonb };

    public static NpgsqlParameter Time(DateTimeOffset value) => new() { Value = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };

    public static NpgsqlParameter NullableTime(DateTimeOffset? value) => new() { Value = value is { } v ? v.ToUniversalTime() : DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz };
}

// In a dry run it marks the transaction (so the Postgres backstop refuses its commit) and records the event; with an
// idempotency claim it marks the key committed in the same transaction (spec 0006). Outside a dry run it marks the
// Outbox wake signal, which the commit point pulses after a real commit (spec 0008).
internal sealed class OutboxWriter(ITenantContext tenant, DryRunContext dryRun, IdempotencyClaim claim, EventCatalog events, CommitSignals signals) : IOutboxWriter
{
    private const string Sql = """
        INSERT INTO core.outbox_events (id, type, resource, organization_id, project_id, actor_type, actor_id, payload, occurred_at, call_run_id, call_depth)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)
        """;

    // The rows of one statement keep the items' order, so the relay keeps it too.
    private const string ManySql = """
        INSERT INTO core.outbox_events (id, type, resource, organization_id, project_id, actor_type, actor_id, payload, occurred_at, call_run_id, call_depth)
        SELECT e.id, $2, e.resource, $4, $5, $6, $7, e.payload, $9, $10, $11
        FROM unnest($1::uuid[], $3::text[], $8::jsonb[]) WITH ORDINALITY AS e(id, resource, payload, n)
        ORDER BY e.n
        """;

    private const int BatchSize = 500;

    private const string MarkDryRun = "SELECT set_config('orvano.dry_run', 'on', true)";

    public Task WriteAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, EventDefinition<T> definition, OrganizationId? organizationId, ProjectId? projectId, string? resource, T payload, DateTimeOffset occurredAt, CancellationToken cancellationToken) =>
        WriteManyAsync(connection, transaction, definition, organizationId, projectId, [(resource, payload)], occurredAt, anonymous: false, cancellationToken);

    public async Task WriteManyAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, EventDefinition<T> definition, OrganizationId? organizationId, ProjectId? projectId,
        IReadOnlyList<(string? Resource, T Payload)> items, DateTimeOffset occurredAt, bool anonymous, CancellationToken cancellationToken)
    {
        WriterGuard.RequireOpenTransaction(connection, transaction);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(items);
        if (!events.IsRegistered(definition))
        {
            throw new InvalidOperationException($"The event '{definition.Type}' is not registered. Add it with AddEvents.");
        }

        foreach (var (resource, _) in items)
        {
            if (definition.Resource is null && resource is not null)
            {
                throw new ArgumentException($"The event '{definition.Type}' declares no resource noun, so it takes no resource.", nameof(items));
            }

            if (definition.Resource is { } noun && !EventTopic.IsValidResource(resource, definition.ResourceParts))
            {
                throw new ArgumentException($"The event '{definition.Type}' needs a {noun} resource: one name per noun, joined by dots, each 1 to 63 lowercase letters, digits, underscores or hyphens.", nameof(items));
            }
        }

        if (items.Count == 0)
        {
            return;
        }

        var type = definition.Type;
        // Checked first: a guest has no caller set, and reading the actor would throw.
        var (actorType, actorId) = anonymous ? (ActorType.Anonymous.ToName(), (Guid?)null) : (tenant.Actor.Type.ToName(), tenant.Actor.Id);
        var json = items.Select(item => JsonSerializer.Serialize(item.Payload, definition.TypeInfo)).ToList();

        // Spec 0064, AC-11: a function key's events carry its run and depth, so a trigger they fire runs one deeper.
        var chain = !anonymous && tenant.Actor.Type == ActorType.Function ? tenant.CallChain : null;

        if (dryRun.Active)
        {
            await using var mark = new NpgsqlCommand(MarkDryRun, connection, transaction);
            await mark.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        for (var start = 0; start < items.Count; start += BatchSize)
        {
            var count = Math.Min(BatchSize, items.Count - start);
            await using var command = new NpgsqlCommand(count == 1 ? Sql : ManySql, connection, transaction);
            if (count == 1)
            {
                command.Parameters.Add(WriterGuard.Uuid(EventId.New().Value));
                command.Parameters.Add(WriterGuard.Text(type));
                command.Parameters.Add(WriterGuard.Text(items[start].Resource));
                command.Parameters.Add(WriterGuard.Uuid(organizationId?.Value));
                command.Parameters.Add(WriterGuard.Uuid(projectId?.Value));
                command.Parameters.Add(WriterGuard.Text(actorType));
                command.Parameters.Add(WriterGuard.Uuid(actorId));
                command.Parameters.Add(WriterGuard.Jsonb(json[start]));
                command.Parameters.Add(WriterGuard.Time(occurredAt));
            }
            else
            {
                command.Parameters.Add(new NpgsqlParameter { Value = Enumerable.Range(0, count).Select(_ => EventId.New().Value).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
                command.Parameters.Add(WriterGuard.Text(type));
                command.Parameters.Add(new NpgsqlParameter { Value = items.Skip(start).Take(count).Select(i => i.Resource).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
                command.Parameters.Add(WriterGuard.Uuid(organizationId?.Value));
                command.Parameters.Add(WriterGuard.Uuid(projectId?.Value));
                command.Parameters.Add(WriterGuard.Text(actorType));
                command.Parameters.Add(WriterGuard.Uuid(actorId));
                command.Parameters.Add(new NpgsqlParameter { Value = json.Skip(start).Take(count).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Jsonb });
                command.Parameters.Add(WriterGuard.Time(occurredAt));
            }

            command.Parameters.Add(WriterGuard.Uuid(chain?.RunId));
            command.Parameters.Add(new NpgsqlParameter { Value = chain is null ? DBNull.Value : (short)chain.Depth, NpgsqlDbType = NpgsqlDbType.Smallint });
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (dryRun.Active)
        {
            foreach (var text in json)
            {
                dryRun.RecordEvent(type, text);
            }
        }
        else
        {
            signals.Mark(PipelineSignal.Outbox);
        }

        await claim.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class AuditWriter(ITenantContext tenant) : IAuditWriter
{
    /// <summary>The literal actor type of an <see cref="AuditEntry.Anonymous"/> row. Feature 16 maps it when reading.</summary>
    public const string AnonymousActorType = "anonymous";

    private const string Sql = """
        INSERT INTO core.audit_events (id, organization_id, project_id, actor_type, actor_id, actor_name, action, target_type, target_id, diff, ip, request_id, occurred_at, mcp_tool)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
        """;

    private const string ManySql = """
        INSERT INTO core.audit_events (id, organization_id, project_id, actor_type, actor_id, actor_name, action, target_type, target_id, diff, ip, request_id, occurred_at, mcp_tool)
        SELECT a.id, a.organization_id, a.project_id, a.actor_type, a.actor_id, a.actor_name, a.action, a.target_type, a.target_id, a.diff, $11, $12, a.occurred_at, a.mcp_tool
        FROM unnest($1::uuid[], $2::uuid[], $3::uuid[], $4::text[], $5::uuid[], $6::text[], $7::text[], $8::text[], $9::text[], $10::jsonb[], $13::timestamptz[], $14::text[])
          WITH ORDINALITY AS a(id, organization_id, project_id, actor_type, actor_id, actor_name, action, target_type, target_id, diff, occurred_at, mcp_tool, n)
        ORDER BY a.n
        """;

    private const int BatchSize = 500;

    public async Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AuditEntry entry, CancellationToken cancellationToken)
    {
        WriterGuard.RequireOpenTransaction(connection, transaction);
        ArgumentNullException.ThrowIfNull(entry);
        WriterGuard.RequireName(entry.Action, nameof(entry));

        // Checked first: an anonymous row is written where no caller is set, and reading the actor would throw.
        var (actorType, actorId, actorName, mcpTool) = ActorOf(entry);

        await using var command = new NpgsqlCommand(Sql, connection, transaction);
        command.Parameters.Add(WriterGuard.Uuid(AuditEventId.New().Value));
        command.Parameters.Add(WriterGuard.Uuid(entry.OrganizationId?.Value));
        command.Parameters.Add(WriterGuard.Uuid(entry.ProjectId?.Value));
        command.Parameters.Add(WriterGuard.Text(actorType));
        command.Parameters.Add(WriterGuard.Uuid(actorId));
        command.Parameters.Add(WriterGuard.Text(actorName));
        command.Parameters.Add(WriterGuard.Text(entry.Action));
        command.Parameters.Add(WriterGuard.Text(entry.TargetType));
        command.Parameters.Add(WriterGuard.Text(entry.TargetId));
        command.Parameters.Add(WriterGuard.Jsonb(entry.Diff?.GetRawText()));
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)tenant.ClientIp ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Inet });
        command.Parameters.Add(WriterGuard.Uuid(tenant.RequestId?.Value));
        command.Parameters.Add(WriterGuard.Time(entry.OccurredAt));
        command.Parameters.Add(WriterGuard.Text(mcpTool));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task WriteManyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<AuditEntry> entries, CancellationToken cancellationToken)
    {
        WriterGuard.RequireOpenTransaction(connection, transaction);
        ArgumentNullException.ThrowIfNull(entries);
        foreach (var entry in entries)
        {
            ArgumentNullException.ThrowIfNull(entry, nameof(entries));
            WriterGuard.RequireName(entry.Action, nameof(entries));
        }

        if (entries.Count == 1)
        {
            await WriteAsync(connection, transaction, entries[0], cancellationToken).ConfigureAwait(false);
            return;
        }

        for (var start = 0; start < entries.Count; start += BatchSize)
        {
            var batch = entries.Skip(start).Take(BatchSize).ToList();
            var actors = batch.Select(ActorOf).ToList();
            await using var command = new NpgsqlCommand(ManySql, connection, transaction);
            command.Parameters.Add(Array(batch.Select(_ => (Guid?)AuditEventId.New().Value), NpgsqlDbType.Uuid));
            command.Parameters.Add(Array(batch.Select(e => e.OrganizationId?.Value), NpgsqlDbType.Uuid));
            command.Parameters.Add(Array(batch.Select(e => e.ProjectId?.Value), NpgsqlDbType.Uuid));
            command.Parameters.Add(Array(actors.Select(a => a.Type), NpgsqlDbType.Text));
            command.Parameters.Add(Array(actors.Select(a => a.Id), NpgsqlDbType.Uuid));
            command.Parameters.Add(Array(actors.Select(a => a.Name), NpgsqlDbType.Text));
            command.Parameters.Add(Array(batch.Select(e => e.Action), NpgsqlDbType.Text));
            command.Parameters.Add(Array(batch.Select(e => e.TargetType), NpgsqlDbType.Text));
            command.Parameters.Add(Array(batch.Select(e => e.TargetId), NpgsqlDbType.Text));
            command.Parameters.Add(Array(batch.Select(e => e.Diff?.GetRawText()), NpgsqlDbType.Jsonb));
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)tenant.ClientIp ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Inet });
            command.Parameters.Add(WriterGuard.Uuid(tenant.RequestId?.Value));
            command.Parameters.Add(new NpgsqlParameter { Value = batch.Select(e => e.OccurredAt.UtcDateTime).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz });
            command.Parameters.Add(Array(actors.Select(a => a.McpTool), NpgsqlDbType.Text));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Spec 0080, AC-3: the MCP tool mark goes only on an agent's row, so ck_audit_events_mcp_tool never refuses a write.
    private (string Type, Guid? Id, string? Name, string? McpTool) ActorOf(AuditEntry entry) =>
        entry.Anonymous
            ? (AnonymousActorType, null, null, null)
            : (tenant.Actor.Type.ToName(), tenant.Actor.Id, tenant.Actor.Name, tenant.Actor.Type == ActorType.Agent ? tenant.McpTool : null);

    private static NpgsqlParameter Array<TValue>(IEnumerable<TValue> values, NpgsqlDbType type) =>
        new() { Value = values.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | type };
}
