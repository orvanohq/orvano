using System.Text.Json;
using Npgsql;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Scheduling;

/// <summary>A schedule made at runtime: a cron line that adds a job of a registered kind.</summary>
/// <param name="Name">Unique, 1 to 200 characters.</param>
/// <param name="Cron">A 5 field cron line, such as <c>0 9 * * *</c>.</param>
/// <param name="Job">The registered kind of the jobs it adds.</param>
/// <param name="Payload">The payload of every job it adds.</param>
public sealed record ScheduleRequest<T>(string Name, string Cron, JobDefinition<T> Job, T Payload)
{
    /// <summary>An IANA time zone; <c>UTC</c> by default.</summary>
    public string TimeZone { get; init; } = "UTC";

    /// <summary>The organization copied onto each job, when any.</summary>
    public OrganizationId? OrganizationId { get; init; }

    /// <summary>The project copied onto each job, when any.</summary>
    public ProjectId? ProjectId { get; init; }

    /// <summary>Whether it fires; <see langword="true"/> by default.</summary>
    public bool Enabled { get; init; } = true;
}

/// <summary>
/// Changes schedules inside the caller's open transaction, so a schedule commits or rolls back with the change that
/// made it (spec 0008, "The scheduler"). Schedules declared in code with <c>AddSchedule</c> cannot be changed here.
/// </summary>
public interface IScheduler
{
    /// <summary>
    /// Creates or changes a schedule by name and returns its ID. A change of the cron line, the time zone or
    /// <c>Enabled</c> works out the next run again from now. Throws <see cref="ArgumentException"/> for a bad cron line
    /// or time zone, and <see cref="InvalidOperationException"/> without the caller's open transaction, for a kind that
    /// was not registered, or for the name of a schedule declared in code.
    /// </summary>
    Task<ScheduleId> UpsertAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, ScheduleRequest<T> request, CancellationToken cancellationToken);

    /// <summary>Deletes a schedule made at runtime by name, and returns whether one was deleted.</summary>
    Task<bool> DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string name, CancellationToken cancellationToken);
}

internal sealed class Scheduler(JobRegistry jobs, DryRunContext dryRun, IdempotencyClaim claim, CommitSignals signals, TimeProvider time) : IScheduler
{
    private const string Upsert = """
        INSERT INTO core.schedules AS s (id, name, source, cron, time_zone, job_kind, payload, organization_id, project_id, enabled, next_run_at, created_at, updated_at)
        VALUES ($1, $2, 'data', $3, $4, $5, $6, $7, $8, $9, $10, $11, $11)
        ON CONFLICT (name) DO UPDATE SET
          cron = EXCLUDED.cron, time_zone = EXCLUDED.time_zone, job_kind = EXCLUDED.job_kind, payload = EXCLUDED.payload,
          organization_id = EXCLUDED.organization_id, project_id = EXCLUDED.project_id, enabled = EXCLUDED.enabled,
          next_run_at = CASE
            WHEN s.cron <> EXCLUDED.cron OR s.time_zone <> EXCLUDED.time_zone OR s.enabled <> EXCLUDED.enabled OR s.next_run_at IS NULL
            THEN EXCLUDED.next_run_at ELSE s.next_run_at END,
          updated_at = EXCLUDED.updated_at
        WHERE s.source = 'data'
        RETURNING id
        """;

    private const string Delete = "DELETE FROM core.schedules WHERE name = $1 AND source = 'data'";

    private const string MarkDryRun = "SELECT set_config('orvano.dry_run', 'on', true)";

    public async Task<ScheduleId> UpsertAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, ScheduleRequest<T> request, CancellationToken cancellationToken)
    {
        WriterGuard.RequireOpenTransaction(connection, transaction);
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 200)
        {
            throw new ArgumentException("A schedule name is 1 to 200 characters.", nameof(request));
        }

        if (!jobs.IsRegistered(request.Job))
        {
            throw new InvalidOperationException($"The job kind '{request.Job.Kind}' is not registered. Add it with AddJob.");
        }

        var schedule = CronSchedule.Parse(request.Cron, request.TimeZone);
        await MarkDryRunAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

        var now = time.GetUtcNow();
        Guid id;
        await using (var command = new NpgsqlCommand(Upsert, connection, transaction))
        {
            command.Parameters.Add(WriterGuard.Uuid(ScheduleId.New().Value));
            command.Parameters.Add(WriterGuard.Text(request.Name));
            command.Parameters.Add(WriterGuard.Text(schedule.Cron));
            command.Parameters.Add(WriterGuard.Text(request.TimeZone));
            command.Parameters.Add(WriterGuard.Text(request.Job.Kind));
            command.Parameters.Add(WriterGuard.Jsonb(JsonSerializer.Serialize(request.Payload, request.Job.TypeInfo)));
            command.Parameters.Add(WriterGuard.Uuid(request.OrganizationId?.Value));
            command.Parameters.Add(WriterGuard.Uuid(request.ProjectId?.Value));
            command.Parameters.Add(new NpgsqlParameter { Value = request.Enabled, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Boolean });
            command.Parameters.Add(WriterGuard.NullableTime(request.Enabled ? schedule.Next(now) : null));
            command.Parameters.Add(WriterGuard.Time(now));
            id = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as Guid?
                ?? throw new InvalidOperationException($"The schedule '{request.Name}' is declared in code, so only the code can change it.");
        }

        await AfterChangeAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        return ScheduleId.From(id);
    }

    public async Task<bool> DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string name, CancellationToken cancellationToken)
    {
        WriterGuard.RequireOpenTransaction(connection, transaction);
        ArgumentException.ThrowIfNullOrEmpty(name);
        await MarkDryRunAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

        int deleted;
        await using (var command = new NpgsqlCommand(Delete, connection, transaction))
        {
            command.Parameters.Add(WriterGuard.Text(name));
            deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await AfterChangeAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        return deleted > 0;
    }

    private async Task MarkDryRunAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        if (dryRun.Active)
        {
            await using var mark = new NpgsqlCommand(MarkDryRun, connection, transaction);
            await mark.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task AfterChangeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await claim.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            signals.Mark(PipelineSignal.Schedules);
        }
    }
}
