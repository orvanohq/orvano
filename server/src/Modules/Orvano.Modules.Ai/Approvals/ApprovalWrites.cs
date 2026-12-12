using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Wire.Events;

namespace Orvano.Modules.Ai.Approvals;

/// <summary>
/// The approval rows' changes, events and audit rows (spec 0061, "Events"), written in the caller's transaction. No
/// payload or audit row holds the preview lines, the reason text or the digest.
/// </summary>
internal static class ApprovalWrites
{
    private const string Target = "approval";

    private const string DecideSql = """
        UPDATE ai.approvals
        SET status = $2, void_reason = $3, note = $4, decided_by = $5, decided_at = $6, updated_at = $6
        WHERE id = $1 AND status = 'pending'
        """;

    public static async Task RequestedAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction transaction,
        Approval approval, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await outbox.WriteAsync(connection, transaction, ApprovalRequested.Definition, approval.OrganizationId, approval.ProjectId, null,
            new ApprovalRequested(approval.Id, approval.Kind, approval.TargetDisplayId, approval.AgentTokenId, approval.Title, approval.ExpiresAt),
            now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(ApprovalRequested.EventType, Target, approval.Id.ToString(),
            AuditDiff.Of(null, [("kind", approval.Kind), ("target_id", approval.TargetDisplayId), ("title", approval.Title),
                ("status", ApprovalStatuses.Pending), ("expires_at", approval.ExpiresAt)]),
            approval.OrganizationId, approval.ProjectId, now), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stores a decision already made on <paramref name="approval"/> (its status is no longer pending) with a raw update
    /// guarded by <c>status = 'pending'</c>, then writes its event and audit row. Answers <see langword="false"/> and
    /// writes nothing when the row was no longer pending.
    /// </summary>
    public static async Task<bool> DecidedAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction transaction,
        Approval approval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approval);
        var now = approval.DecidedAt ?? throw new InvalidOperationException("The approval is not decided.");
        await using (var update = new NpgsqlCommand(DecideSql, connection, transaction))
        {
            update.Parameters.Add(new NpgsqlParameter { Value = approval.Id.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            update.Parameters.Add(new NpgsqlParameter { Value = approval.Status, NpgsqlDbType = NpgsqlDbType.Text });
            update.Parameters.Add(new NpgsqlParameter { Value = (object?)approval.VoidReason ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            update.Parameters.Add(new NpgsqlParameter { Value = (object?)approval.Note ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            update.Parameters.Add(new NpgsqlParameter { Value = (object?)approval.DecidedBy?.Value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            update.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                return false;
            }
        }

        switch (approval.Status)
        {
            case ApprovalStatuses.Approved or ApprovalStatuses.Rejected:
                var definition = approval.Status == ApprovalStatuses.Approved ? ApprovalDecided.Approved : ApprovalDecided.Rejected;
                await outbox.WriteAsync(connection, transaction, definition, approval.OrganizationId, approval.ProjectId, null,
                    new ApprovalDecided(approval.Id, approval.Kind, approval.TargetDisplayId, approval.AgentTokenId), now, cancellationToken).ConfigureAwait(false);
                await audit.WriteAsync(connection, transaction, new AuditEntry(definition.Type, Target, approval.Id.ToString(),
                    AuditDiff.Of([("status", ApprovalStatuses.Pending)], [("status", approval.Status), ("note", approval.Note), ("decided_by", approval.DecidedBy?.ToString())]),
                    approval.OrganizationId, approval.ProjectId, now), cancellationToken).ConfigureAwait(false);
                break;
            case ApprovalStatuses.Voided:
                await outbox.WriteAsync(connection, transaction, ApprovalVoided.Definition, approval.OrganizationId, approval.ProjectId, null,
                    new ApprovalVoided(approval.Id, approval.Kind, approval.TargetDisplayId, approval.AgentTokenId, approval.VoidReason!), now, cancellationToken)
                    .ConfigureAwait(false);
                await audit.WriteAsync(connection, transaction, new AuditEntry(ApprovalVoided.EventType, Target, approval.Id.ToString(),
                    AuditDiff.Of([("status", ApprovalStatuses.Pending)], [("status", ApprovalStatuses.Voided), ("reason", approval.VoidReason)]),
                    approval.OrganizationId, approval.ProjectId, now), cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new InvalidOperationException($"The approval {approval.Id} is {approval.Status}, which is no decision.");
        }

        return true;
    }
}
