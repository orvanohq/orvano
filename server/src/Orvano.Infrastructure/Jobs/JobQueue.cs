using System.Text.Json;
using Npgsql;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Pipeline;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Jobs;

/// <summary>Where and when a new job runs.</summary>
public sealed record EnqueueOptions
{
    /// <summary>Not before this time; now when <see langword="null"/>.</summary>
    public DateTimeOffset? RunAt { get; init; }

    /// <summary>When set, no second queued or running job may hold the same key. Up to 200 characters.</summary>
    public string? DedupeKey { get; init; }

    /// <summary>The organization the job works for, when any.</summary>
    public OrganizationId? OrganizationId { get; init; }

    /// <summary>The project the job works for, when any.</summary>
    public ProjectId? ProjectId { get; init; }
}

/// <summary>
/// Adds jobs inside the caller's open transaction, so a job commits or rolls back with the change that caused it
/// (spec 0008, "The job queue"). Inside a tenant transaction, call it through <c>RunAsPlatformAsync</c>.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "It is a queue; spec 0008 names it IJobQueue.")]
public interface IJobQueue
{
    /// <summary>
    /// Adds one job and returns its ID, or <see langword="null"/> when <see cref="EnqueueOptions.DedupeKey"/> already
    /// belongs to a queued or running job. Throws <see cref="InvalidOperationException"/> without the caller's open
    /// transaction or for a definition that was not registered with <c>AddJob</c>.
    /// </summary>
    Task<JobId?> EnqueueAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, JobDefinition<T> definition, T payload, EnqueueOptions? options, CancellationToken cancellationToken);
}

// Like the outbox writer: in a dry run it marks the transaction so the backstop trigger refuses a stray commit, it marks
// the request's idempotency key committed, and outside a dry run it marks the Jobs signal when the job is due now.
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "It is a queue; spec 0008 names it.")]
internal sealed class JobQueue(JobRegistry registry, DryRunContext dryRun, IdempotencyClaim claim, CommitSignals signals, TimeProvider time, PipelineMetrics metrics) : IJobQueue
{
    private const string Insert = """
        INSERT INTO core.jobs (id, kind, payload, organization_id, project_id, state, run_at, attempts, dedupe_key, created_at)
        VALUES ($1, $2, $3, $4, $5, 'queued', $6, 0, $7, $8)
        ON CONFLICT (dedupe_key) WHERE dedupe_key IS NOT NULL AND state <> 'dead' DO NOTHING
        RETURNING id
        """;

    private const string MarkDryRun = "SELECT set_config('orvano.dry_run', 'on', true)";

    public Task<JobId?> EnqueueAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, JobDefinition<T> definition, T payload, EnqueueOptions? options, CancellationToken cancellationToken)
    {
        WriterGuard.RequireOpenTransaction(connection, transaction);
        ArgumentNullException.ThrowIfNull(definition);
        if (!registry.IsRegistered(definition))
        {
            throw new InvalidOperationException($"The job kind '{definition.Kind}' is not registered. Add it with AddJob.");
        }

        return EnqueueRawAsync(connection, transaction, definition.Kind, JsonSerializer.Serialize(payload, definition.TypeInfo), options, cancellationToken);
    }

    internal async Task<JobId?> EnqueueRawAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string kind, string payloadJson, EnqueueOptions? options, CancellationToken cancellationToken)
    {
        WriterGuard.RequireOpenTransaction(connection, transaction);
        options ??= new EnqueueOptions();
        if (options.DedupeKey is { Length: > 200 })
        {
            throw new ArgumentException("A dedupe key is at most 200 characters.", nameof(options));
        }

        if (dryRun.Active)
        {
            await using var mark = new NpgsqlCommand(MarkDryRun, connection, transaction);
            await mark.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var now = time.GetUtcNow();
        var runAt = options.RunAt ?? now;
        JobId? id;
        await using (var command = new NpgsqlCommand(Insert, connection, transaction))
        {
            command.Parameters.Add(WriterGuard.Uuid(JobId.New().Value));
            command.Parameters.Add(WriterGuard.Text(kind));
            command.Parameters.Add(WriterGuard.Jsonb(payloadJson));
            command.Parameters.Add(WriterGuard.Uuid(options.OrganizationId?.Value));
            command.Parameters.Add(WriterGuard.Uuid(options.ProjectId?.Value));
            command.Parameters.Add(WriterGuard.Time(runAt));
            command.Parameters.Add(WriterGuard.Text(options.DedupeKey));
            command.Parameters.Add(WriterGuard.Time(now));
            id = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is Guid value ? JobId.From(value) : null;
        }

        await claim.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

        if (id is not null && !dryRun.Active)
        {
            metrics.JobEnqueued(kind);
            if (runAt <= now)
            {
                signals.Mark(PipelineSignal.Jobs);
            }
        }

        return id;
    }
}
