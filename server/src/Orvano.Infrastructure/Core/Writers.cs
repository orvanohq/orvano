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
/// <c>anonymous</c>, with no actor ID or name, and the tenant context's actor is not read. <c>ActorType</c> has no such
/// member, so no event can carry it.
/// </param>
public sealed record AuditEntry(string Action, string TargetType, string? TargetId, JsonElement? Diff, OrganizationId? OrganizationId, ProjectId? ProjectId, DateTimeOffset OccurredAt, bool Anonymous = false);

/// <summary>Writes an audit row into <c>core.audit_events</c> inside the caller's open transaction.</summary>
public interface IAuditWriter
{
    /// <summary>Inserts one row. Throws <see cref="InvalidOperationException"/> without the caller's open transaction.</summary>
    Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AuditEntry entry, CancellationToken cancellationToken);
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
        INSERT INTO core.outbox_events (id, type, resource, organization_id, project_id, actor_type, actor_id, payload, occurred_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
        """;

    private const string MarkDryRun = "SELECT set_config('orvano.dry_run', 'on', true)";

    public async Task WriteAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, EventDefinition<T> definition, OrganizationId? organizationId, ProjectId? projectId, string? resource, T payload, DateTimeOffset occurredAt, CancellationToken cancellationToken)
    {
        WriterGuard.RequireOpenTransaction(connection, transaction);
        ArgumentNullException.ThrowIfNull(definition);
        if (!events.IsRegistered(definition))
        {
            throw new InvalidOperationException($"The event '{definition.Type}' is not registered. Add it with AddEvents.");
        }

        if (definition.Resource is null && resource is not null)
        {
            throw new ArgumentException($"The event '{definition.Type}' declares no resource noun, so it takes no resource.", nameof(resource));
        }

        if (definition.Resource is { } noun && !EventTopic.IsValidResource(resource))
        {
            throw new ArgumentException($"The event '{definition.Type}' needs a {noun} name of 1 to 63 lowercase letters, digits, underscores or hyphens.", nameof(resource));
        }

        var type = definition.Type;
        var actor = tenant.Actor;
        var json = JsonSerializer.Serialize(payload, definition.TypeInfo);

        if (dryRun.Active)
        {
            await using var mark = new NpgsqlCommand(MarkDryRun, connection, transaction);
            await mark.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var command = new NpgsqlCommand(Sql, connection, transaction))
        {
            command.Parameters.Add(WriterGuard.Uuid(EventId.New().Value));
            command.Parameters.Add(WriterGuard.Text(type));
            command.Parameters.Add(WriterGuard.Text(resource));
            command.Parameters.Add(WriterGuard.Uuid(organizationId?.Value));
            command.Parameters.Add(WriterGuard.Uuid(projectId?.Value));
            command.Parameters.Add(WriterGuard.Text(actor.Type.ToName()));
            command.Parameters.Add(WriterGuard.Uuid(actor.Id));
            command.Parameters.Add(WriterGuard.Jsonb(json));
            command.Parameters.Add(WriterGuard.Time(occurredAt));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (dryRun.Active)
        {
            dryRun.RecordEvent(type, json);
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
        INSERT INTO core.audit_events (id, organization_id, project_id, actor_type, actor_id, actor_name, action, target_type, target_id, diff, ip, request_id, occurred_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)
        """;

    public async Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AuditEntry entry, CancellationToken cancellationToken)
    {
        WriterGuard.RequireOpenTransaction(connection, transaction);
        ArgumentNullException.ThrowIfNull(entry);
        WriterGuard.RequireName(entry.Action, nameof(entry));

        // Checked first: an anonymous row is written where no caller is set, and reading the actor would throw.
        var (actorType, actorId, actorName) = entry.Anonymous
            ? (AnonymousActorType, (Guid?)null, (string?)null)
            : (tenant.Actor.Type.ToName(), tenant.Actor.Id, tenant.Actor.Name);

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
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
