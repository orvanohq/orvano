using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Ai.AgentTokens.Ending;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.Approvals.Lifecycle;

/// <summary>The payload of <c>ai.recheck_approvals</c>.</summary>
/// <param name="ProjectId">The project whose pending approvals to check.</param>
/// <param name="ApprovalId">The approval a <c>migration.applied</c> ran for, or <see langword="null"/>.</param>
/// <param name="DecidedBy">That event's actor, when it was a person.</param>
/// <param name="DecidedAt">That event's time.</param>
/// <param name="TargetKind">The approval kind of a deleted target (spec 0067, AC-13), or <see langword="null"/>; jobs queued before it read null.</param>
/// <param name="TargetId">The deleted target's ID, with <paramref name="TargetKind"/>.</param>
internal sealed record RecheckApprovals(ProjectId ProjectId, ApprovalId? ApprovalId, AccountId? DecidedBy, DateTimeOffset? DecidedAt,
    string? TargetKind = null, Guid? TargetId = null);

/// <summary>The JSON metadata of the approval jobs' payloads.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(RecheckApprovals))]
[JsonSerializable(typeof(NoPayload))]
internal sealed partial class ApprovalJobsJsonContext : JsonSerializerContext;

/// <summary>The approval queue's job kinds (spec 0061, AC-15, AC-16).</summary>
internal static class ApprovalJobs
{
    /// <summary>Daily at 03:55 UTC, after the agent token trim.</summary>
    public const string TrimCron = "55 3 * * *";

    public static readonly JobDefinition<RecheckApprovals> Recheck =
        new("ai.recheck_approvals", ApprovalJobsJsonContext.Default.RecheckApprovals, new JobOptions());

    public static readonly JobDefinition<NoPayload> Trim =
        new("ai.approvals.trim", ApprovalJobsJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });
}

/// <summary>
/// <c>ai_approvals</c> (spec 0061, AC-15): when a plan is applied or discarded, or an agent token is revoked, queues
/// <c>ai.recheck_approvals</c> for the event's project in the consumer's transaction, one job per event. A
/// <c>migration.applied</c> that ran for an approval carries that approval and its person, for the heal step.
/// </summary>
internal sealed class AiApprovalsConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "ai_approvals";

    public IReadOnlyCollection<EventDefinition>? Types { get; } =
        [MigrationApplied.Definition, MigrationDiscarded.Definition, AgentTokenRevoked.Definition, BucketDeleted.Definition, FunctionDeleted.Definition, SiteDeleted.Definition,
            DatabaseDeleted.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            var envelope = recorded.Event;
            if (envelope.ProjectId is not { } projectId)
            {
                continue;
            }

            ApprovalId? approvalId = null;
            string? targetKind = null;
            Guid? targetId = null;
            switch (envelope.Type)
            {
                case MigrationApplied.Type:
                    approvalId = envelope.Payload.Deserialize(OrvanoJsonContext.Default.MigrationApplied)?.ApprovalId;
                    break;
                case BucketDeleted.Type when envelope.Payload.Deserialize(OrvanoJsonContext.Default.BucketDeleted) is { } bucket:
                    // Spec 0067, AC-13: a target's own delete event settles every pending approval of it.
                    (approvalId, targetKind, targetId) = (bucket.ApprovalId, ApprovalKinds.BucketDelete, bucket.BucketId.Value);
                    break;
                case FunctionDeleted.Type when envelope.Payload.Deserialize(OrvanoJsonContext.Default.FunctionDeleted) is { } function:
                    (approvalId, targetKind, targetId) = (function.ApprovalId, ApprovalKinds.FunctionDelete, function.FunctionId.Value);
                    break;
                case SiteDeleted.Type when envelope.Payload.Deserialize(OrvanoJsonContext.Default.SiteDeleted) is { } site:
                    (approvalId, targetKind, targetId) = (site.ApprovalId, ApprovalKinds.SiteDelete, site.SiteId.Value);
                    break;
                case DatabaseDeleted.Type when envelope.Payload.Deserialize(OrvanoJsonContext.Default.DatabaseDeleted) is { } deleted:
                    // Spec 0094, AC-8: the database's own delete settles its approvals; the recheck voids migrations that went with it.
                    (approvalId, targetKind, targetId) = (deleted.ApprovalId, ApprovalKinds.DatabaseDelete, deleted.DatabaseId.Value);
                    break;
                default:
                    break;
            }

            AccountId? decidedBy = approvalId is not null
                && envelope.Actor is { Type: ActorType.Account, Id: { } person } && AccountId.TryParse(person, null, out var account) ? account : null;
            await queue.EnqueueAsync(context.Connection, context.Transaction, ApprovalJobs.Recheck,
                new RecheckApprovals(projectId, approvalId, decidedBy, approvalId is null ? null : envelope.OccurredAt, targetKind, targetId),
                new EnqueueOptions { DedupeKey = $"ai.recheck_approvals:{envelope.Id}", OrganizationId = envelope.OrganizationId, ProjectId = projectId },
                cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// <c>ai.recheck_approvals</c> (spec 0061, AC-15): holds the project, then first heals the approval a
/// <c>migration.applied</c> ran for when it is still pending (the approve's own commit was lost: it waits for the row,
/// then marks it approved with the person as <c>decided_by</c>), then voids each other live pending approval whose agent
/// lost its cap or whose target can no longer run, by the cheap checks only. Rows an approve holds are skipped. Actor
/// <c>system</c>. Running it twice writes nothing the second time.
/// </summary>
internal sealed partial class RecheckApprovalsJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IServiceProvider services,
    AgentCap cap,
    IOutboxWriter outbox,
    IAuditWriter audit,
    AiMetrics metrics,
    TimeProvider time,
    ILogger<RecheckApprovalsJob> logger) : IJobHandler<RecheckApprovals>
{
    private const string Columns = """
        id, project_id, organization_id, kind, target_id, target_display_id, agent_token_id, agent_name, issued_by, via, title, reason,
        preview::text, digest, status, void_reason, note, decided_by, decided_at, expires_at, created_at, updated_at
        """;

    private const string HealSql = $"SELECT {Columns} FROM ai.approvals WHERE id = $1 FOR NO KEY UPDATE";

    private const string PendingSql = $"SELECT {Columns} FROM ai.approvals WHERE status = 'pending' AND expires_at > $1 ORDER BY id FOR NO KEY UPDATE SKIP LOCKED";

    public async Task HandleAsync(JobContext<RecheckApprovals> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var payload = job.Payload;
        var targets = services.GetServices<IApprovalTarget>().ToDictionary(t => t.Kind, StringComparer.Ordinal);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            // Being deleted: ai.forget_project removes its approvals.
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await AiSql.UseProjectAsync(connection, transaction, payload.ProjectId, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var decisions = new List<Approval>();
        if (payload.ApprovalId is { } ranFor)
        {
            var rows = await ReadAsync(connection, transaction, HealSql, ranFor.Value, cancellationToken).ConfigureAwait(false);
            if (rows is [{ IsPending: true } healed] && payload.DecidedBy is { } person)
            {
                healed.Approve(person, null, payload.DecidedAt ?? now);
                decisions.Add(healed);
            }
        }

        foreach (var approval in await ReadAsync(connection, transaction, PendingSql, now, cancellationToken).ConfigureAwait(false))
        {
            if (decisions.Any(d => d.Id == approval.Id) || !targets.TryGetValue(approval.Kind, out var target))
            {
                continue;
            }

            // Spec 0067, AC-13: the target was deleted by its own event; every other pending approval of it can never run.
            if (payload.TargetKind is { } deletedKind && approval.Kind == deletedKind && approval.TargetId == payload.TargetId)
            {
                approval.Void(null, ApprovalVoidReasons.TargetMissing, now);
                decisions.Add(approval);
                continue;
            }

            // The target first: one that already ran under this approval heals it, whatever the agent's cap says now.
            var check = await target.CheckAsync(approval.ProjectId, approval.TargetId, approval.Digest, approval.Id, cancellationToken).ConfigureAwait(false);
            if (check is { Ran: true, RanBy: { } ranBy })
            {
                approval.Approve(ranBy, null, check.RanAt ?? now);
                decisions.Add(approval);
                continue;
            }

            var capped = await cap.CheckAsync(connection, transaction, approval, target.RequiredScope, now, hold: false, cancellationToken).ConfigureAwait(false);
            var reason = capped.VoidReason ?? check.VoidReason;
            if (reason is not null)
            {
                approval.Void(null, reason, now);
                decisions.Add(approval);
            }
        }

        var written = new List<Approval>();
        foreach (var decision in decisions)
        {
            if (await ApprovalWrites.DecidedAsync(outbox, audit, connection, transaction, decision, cancellationToken).ConfigureAwait(false))
            {
                written.Add(decision);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        foreach (var decision in written)
        {
            if (decision.Status == ApprovalStatuses.Voided)
            {
                metrics.ApprovalVoided(decision.Kind, decision.VoidReason!);
            }
            else
            {
                metrics.ApprovalDecided(decision.Kind, decision.Status);
            }

            LogRechecked(logger, decision.Id, decision.Status, decision.VoidReason ?? "none");
        }
    }

    private static async Task<List<Approval>> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, object parameter, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(parameter is Guid
            ? new NpgsqlParameter { Value = parameter, NpgsqlDbType = NpgsqlDbType.Uuid }
            : new NpgsqlParameter { Value = parameter, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<Approval>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(Approval.Load(
                ApprovalId.From(reader.GetGuid(0)), ProjectId.From(reader.GetGuid(1)), OrganizationId.From(reader.GetGuid(2)), reader.GetString(3),
                reader.GetGuid(4), reader.GetString(5), AgentTokenId.From(reader.GetGuid(6)), reader.GetString(7), AccountId.From(reader.GetGuid(8)),
                reader.GetString(9), reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetString(11), reader.GetString(12),
                reader.GetFieldValue<byte[]>(13), reader.GetString(14), reader.IsDBNull(15) ? null : reader.GetString(15),
                reader.IsDBNull(16) ? null : reader.GetString(16), reader.IsDBNull(17) ? null : AccountId.From(reader.GetGuid(17)),
                reader.IsDBNull(18) ? null : reader.GetFieldValue<DateTimeOffset>(18), reader.GetFieldValue<DateTimeOffset>(19),
                reader.GetFieldValue<DateTimeOffset>(20), reader.GetFieldValue<DateTimeOffset>(21)));
        }

        return rows;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Rechecked approval {ApprovalId}: {Status} ({VoidReason})")]
    private static partial void LogRechecked(ILogger logger, ApprovalId approvalId, string status, string voidReason);
}

/// <summary>
/// <c>ai.approvals.trim</c> (spec 0061, AC-16): daily, for each project under its wall, deletes approvals that ended
/// (decided, or pending past their expiry) more than <c>Ai:Approvals:KeepDecided</c> ago, skipping a row an approve holds.
/// No event: a named exception to the outbox rule.
/// </summary>
internal sealed partial class TrimApprovalsJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IOptions<AiOptions> options,
    TimeProvider time,
    ILogger<TrimApprovalsJob> logger) : IJobHandler<NoPayload>
{
    private const string TrimSql = """
        DELETE FROM ai.approvals WHERE id IN (
          SELECT id FROM ai.approvals WHERE coalesce(decided_at, expires_at) < $1 FOR UPDATE SKIP LOCKED)
        """;

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var cutOff = time.GetUtcNow() - options.Value.Approvals.KeepDecided;
        var trimmed = 0;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await AiSql.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
            await using (var delete = new NpgsqlCommand(TrimSql, connection, transaction))
            {
                delete.Parameters.Add(new NpgsqlParameter { Value = cutOff, NpgsqlDbType = NpgsqlDbType.TimestampTz });
                trimmed += await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        LogTrimmed(logger, trimmed);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed {Count} approvals that ended long ago")]
    private static partial void LogTrimmed(ILogger logger, int count);
}
