using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Core;

/// <summary>
/// Writes a domain event into <c>core.outbox_events</c> inside the caller's open transaction, so the event commits or
/// rolls back with the change it describes. The actor comes from <see cref="ITenantContext"/>.
/// </summary>
public interface IOutboxWriter
{
    /// <summary>Inserts one event. Throws <see cref="InvalidOperationException"/> without the caller's open transaction.</summary>
    /// <param name="connection">The caller's connection.</param>
    /// <param name="transaction">The caller's open transaction on that connection.</param>
    /// <param name="type">Lowercase <c>&lt;noun&gt;.&lt;past tense verb&gt;</c>, such as <c>project.created</c>.</param>
    /// <param name="organizationId">The organization the event belongs to, when any.</param>
    /// <param name="projectId">The project the event belongs to, when any.</param>
    /// <param name="payload">The payload, a type from <c>Orvano.Wire/Events</c>. Never a secret.</param>
    /// <param name="typeInfo">The payload's source generated JSON metadata.</param>
    /// <param name="occurredAt">When the change happened: the caller's one <see cref="TimeProvider"/> read for this change, so the event, the audit row and the changed rows carry the same time.</param>
    /// <param name="cancellationToken">Cancels the insert.</param>
    Task WriteAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, string type, OrganizationId? organizationId, ProjectId? projectId, T payload, JsonTypeInfo<T> typeInfo, DateTimeOffset occurredAt, CancellationToken cancellationToken);
}

/// <summary>One audit row. The actor, IP and request ID come from <see cref="ITenantContext"/>.</summary>
/// <param name="Action">Lowercase <c>&lt;noun&gt;.&lt;past tense verb&gt;</c>, the same string as the event type.</param>
/// <param name="TargetType">What was changed, such as <c>project</c>.</param>
/// <param name="TargetId">The target's prefixed ID or name, when any.</param>
/// <param name="Diff"><c>{"before": ..., "after": ...}</c> with changed fields only. Never a secret.</param>
/// <param name="OrganizationId">The organization, when any.</param>
/// <param name="ProjectId">The project, when any.</param>
/// <param name="OccurredAt">When the change happened: the caller's one <see cref="TimeProvider"/> read for this change.</param>
public sealed record AuditEntry(string Action, string TargetType, string? TargetId, JsonElement? Diff, OrganizationId? OrganizationId, ProjectId? ProjectId, DateTimeOffset OccurredAt);

/// <summary>Writes an audit row into <c>core.audit_events</c> inside the caller's open transaction.</summary>
public interface IAuditWriter
{
    /// <summary>Inserts one row. Throws <see cref="InvalidOperationException"/> without the caller's open transaction.</summary>
    Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AuditEntry entry, CancellationToken cancellationToken);
}

internal static partial class WriterGuard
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
        if (!EventName().IsMatch(value))
        {
            throw new ArgumentException("Use a lowercase <noun>.<past tense verb>, such as project.created.", parameter);
        }
    }

    public static NpgsqlParameter Uuid(Guid? value) => new() { Value = value is { } v ? v : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid };

    public static NpgsqlParameter Text(string? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text };

    public static NpgsqlParameter Jsonb(string? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Jsonb };

    public static NpgsqlParameter Time(DateTimeOffset value) => new() { Value = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };

    [GeneratedRegex("^[a-z][a-z_]*\\.[a-z][a-z_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex EventName();
}

// In a dry run it marks the transaction (so the Postgres backstop refuses its commit) and records the event; with an
// idempotency claim it marks the key committed in the same transaction (spec 0006).
internal sealed class OutboxWriter(ITenantContext tenant, DryRunContext dryRun, IdempotencyClaim claim) : IOutboxWriter
{
    private const string Sql = """
        INSERT INTO core.outbox_events (id, type, organization_id, project_id, actor_type, actor_id, payload, occurred_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
        """;

    private const string MarkDryRun = "SELECT set_config('orvano.dry_run', 'on', true)";

    public async Task WriteAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, string type, OrganizationId? organizationId, ProjectId? projectId, T payload, JsonTypeInfo<T> typeInfo, DateTimeOffset occurredAt, CancellationToken cancellationToken)
    {
        WriterGuard.RequireOpenTransaction(connection, transaction);
        WriterGuard.RequireName(type, nameof(type));
        ArgumentNullException.ThrowIfNull(typeInfo);
        var actor = tenant.Actor;
        var json = JsonSerializer.Serialize(payload, typeInfo);

        if (dryRun.Active)
        {
            await using var mark = new NpgsqlCommand(MarkDryRun, connection, transaction);
            await mark.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var command = new NpgsqlCommand(Sql, connection, transaction))
        {
            command.Parameters.Add(WriterGuard.Uuid(EventId.New().Value));
            command.Parameters.Add(WriterGuard.Text(type));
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

        await claim.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class AuditWriter(ITenantContext tenant) : IAuditWriter
{
    private const string Sql = """
        INSERT INTO core.audit_events (id, organization_id, project_id, actor_type, actor_id, actor_name, action, target_type, target_id, diff, ip, request_id, occurred_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)
        """;

    public async Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AuditEntry entry, CancellationToken cancellationToken)
    {
        WriterGuard.RequireOpenTransaction(connection, transaction);
        ArgumentNullException.ThrowIfNull(entry);
        WriterGuard.RequireName(entry.Action, nameof(entry));
        var actor = tenant.Actor;

        await using var command = new NpgsqlCommand(Sql, connection, transaction);
        command.Parameters.Add(WriterGuard.Uuid(AuditEventId.New().Value));
        command.Parameters.Add(WriterGuard.Uuid(entry.OrganizationId?.Value));
        command.Parameters.Add(WriterGuard.Uuid(entry.ProjectId?.Value));
        command.Parameters.Add(WriterGuard.Text(actor.Type.ToName()));
        command.Parameters.Add(WriterGuard.Uuid(actor.Id));
        command.Parameters.Add(WriterGuard.Text(actor.Name));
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
