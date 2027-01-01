using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Scheduling;

/// <summary>A schedule declared in code with <c>AddSchedule</c>.</summary>
internal sealed record CodeSchedule(string Name, CronSchedule Schedule, JobDefinition Job, string PayloadJson);

/// <summary>Every schedule declared in code (singleton). A repeated name or an unregistered kind stops startup.</summary>
internal sealed class CodeSchedules
{
    public CodeSchedules(IEnumerable<CodeSchedule> schedules, JobRegistry jobs)
    {
        var byName = new Dictionary<string, CodeSchedule>(StringComparer.Ordinal);
        foreach (var schedule in schedules)
        {
            if (!jobs.IsRegistered(schedule.Job))
            {
                throw new InvalidOperationException($"The schedule '{schedule.Name}' adds jobs of the kind '{schedule.Job.Kind}', which is not registered. Add it with AddJob.");
            }

            if (!byName.TryAdd(schedule.Name, schedule))
            {
                throw new InvalidOperationException($"The schedule '{schedule.Name}' is declared twice.");
            }
        }

        All = [.. byName.Values.OrderBy(s => s.Name, StringComparer.Ordinal)];
    }

    public IReadOnlyList<CodeSchedule> All { get; }
}

/// <summary>
/// Adds jobs from schedules (spec 0008, "The scheduler"). At start it writes every code schedule and removes code
/// schedules no longer declared; then every <c>Scheduler:PollInterval</c>, or on the <c>Schedules</c> signal, it adds one
/// job per due schedule and moves <c>next_run_at</c> from now in the same transaction, so any number of missed runs
/// become one. A run is skipped while the schedule's previous job is still queued or running.
/// </summary>
internal sealed partial class SchedulerService(
    NpgsqlDataSource database,
    CodeSchedules codeSchedules,
    JobRegistry jobs,
    IServiceScopeFactory scopes,
    IPipelineSignals signals,
    DatabaseReadiness readiness,
    TimeProvider time,
    IOptions<SchedulerOptions> options,
    PipelineMetrics metrics,
    ILogger<SchedulerService> logger) : BackgroundService
{
    private const string UpsertCode = """
        INSERT INTO core.schedules AS s (id, name, source, cron, time_zone, job_kind, payload, organization_id, project_id, enabled, next_run_at, created_at, updated_at)
        VALUES ($1, $2, 'code', $3, $4, $5, $6, NULL, NULL, true, $7, $8, $8)
        ON CONFLICT (name) DO UPDATE SET
          source = 'code', cron = EXCLUDED.cron, time_zone = EXCLUDED.time_zone, job_kind = EXCLUDED.job_kind,
          payload = EXCLUDED.payload, organization_id = NULL, project_id = NULL, enabled = true,
          next_run_at = CASE
            WHEN s.cron <> EXCLUDED.cron OR s.time_zone <> EXCLUDED.time_zone OR NOT s.enabled OR s.next_run_at IS NULL
            THEN EXCLUDED.next_run_at ELSE s.next_run_at END,
          updated_at = CASE
            WHEN (s.source, s.cron, s.time_zone, s.job_kind, s.payload, s.enabled) IS DISTINCT FROM ('code', EXCLUDED.cron, EXCLUDED.time_zone, EXCLUDED.job_kind, EXCLUDED.payload, true)
              OR s.organization_id IS NOT NULL OR s.project_id IS NOT NULL
            THEN EXCLUDED.updated_at ELSE s.updated_at END
        """;

    private const string RemoveUndeclared = "DELETE FROM core.schedules WHERE source = 'code' AND name <> ALL($1)";

    private const string Due = """
        SELECT id, name, cron, time_zone, job_kind, payload::text, organization_id, project_id, next_run_at
        FROM core.schedules
        WHERE enabled AND next_run_at <= $1 AND job_kind = ANY($2)
        ORDER BY next_run_at
        LIMIT 100
        FOR UPDATE SKIP LOCKED
        """;

    private const string Fired = "UPDATE core.schedules SET last_run_at = $2, next_run_at = $3 WHERE id = $1";

    private const string Broken = "UPDATE core.schedules SET next_run_at = NULL, updated_at = $2 WHERE id = $1";

    private bool _synced;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                var seen = signals.Generation(PipelineSignal.Schedules);
                try
                {
                    if (!_synced)
                    {
                        await SyncCodeSchedulesAsync(stoppingToken).ConfigureAwait(false);
                    }

                    await TickSchedulesOnceAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    LogTickFailed(logger, exception);
                }

                await signals.WaitAsync(PipelineSignal.Schedules, seen, options.Value.PollInterval, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    /// <summary>Writes every code schedule and deletes code schedules that are no longer declared, in one transaction.</summary>
    internal async Task SyncCodeSchedulesAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        foreach (var code in codeSchedules.All)
        {
            await using var upsert = new NpgsqlCommand(UpsertCode, connection, transaction);
            upsert.Parameters.Add(WriterGuard.Uuid(ScheduleId.New().Value));
            upsert.Parameters.Add(WriterGuard.Text(code.Name));
            upsert.Parameters.Add(WriterGuard.Text(code.Schedule.Cron));
            upsert.Parameters.Add(WriterGuard.Text(code.Schedule.TimeZone));
            upsert.Parameters.Add(WriterGuard.Text(code.Job.Kind));
            upsert.Parameters.Add(WriterGuard.Jsonb(code.PayloadJson));
            upsert.Parameters.Add(WriterGuard.NullableTime(code.Schedule.Next(now)));
            upsert.Parameters.Add(WriterGuard.Time(now));
            await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var remove = new NpgsqlCommand(RemoveUndeclared, connection, transaction))
        {
            remove.Parameters.Add(new NpgsqlParameter { Value = codeSchedules.All.Select(s => s.Name).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            await remove.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _synced = true;
    }

    /// <summary>Fires every due schedule of a kind this process knows (also the test step). Returns how many were due.</summary>
    internal async Task<int> TickSchedulesOnceAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
            var queue = scope.ServiceProvider.GetRequiredService<JobQueue>();
            var commitSignals = scope.ServiceProvider.GetRequiredService<CommitSignals>();

            await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var due = new List<DueSchedule>();
            await using (var select = new NpgsqlCommand(Due, connection, transaction))
            {
                select.Parameters.Add(WriterGuard.Time(now));
                select.Parameters.Add(new NpgsqlParameter { Value = jobs.Kinds.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    due.Add(new DueSchedule(
                        reader.GetGuid(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.GetString(5),
                        reader.IsDBNull(6) ? null : OrganizationId.From(reader.GetGuid(6)),
                        reader.IsDBNull(7) ? null : ProjectId.From(reader.GetGuid(7)),
                        reader.GetFieldValue<DateTimeOffset>(8)));
                }
            }

            var outcomes = new List<string>(due.Count);
            foreach (var schedule in due)
            {
                if (!CronSchedule.TryParse(schedule.Cron, schedule.TimeZone, out var cron, out var error))
                {
                    await using var broken = new NpgsqlCommand(Broken, connection, transaction);
                    broken.Parameters.Add(WriterGuard.Uuid(schedule.Id));
                    broken.Parameters.Add(WriterGuard.Time(now));
                    await broken.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    LogBroken(logger, schedule.Name, error);
                    continue;
                }

                var job = await queue.EnqueueRawAsync(connection, transaction, schedule.JobKind, schedule.PayloadJson, new EnqueueOptions
                {
                    DedupeKey = "schedule:" + schedule.Id.ToString("D"),
                    OrganizationId = schedule.OrganizationId,
                    ProjectId = schedule.ProjectId,
                }, cancellationToken).ConfigureAwait(false);

                await using (var fired = new NpgsqlCommand(Fired, connection, transaction))
                {
                    fired.Parameters.Add(WriterGuard.Uuid(schedule.Id));
                    fired.Parameters.Add(WriterGuard.Time(now));
                    fired.Parameters.Add(WriterGuard.NullableTime(cron.Next(now)));
                    await fired.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                metrics.ScheduleLateness(now - schedule.NextRunAt);
                outcomes.Add(job is null ? "skipped" : "enqueued");
                if (job is null)
                {
                    LogSkipped(logger, schedule.Name);
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            commitSignals.Flush();
            foreach (var outcome in outcomes)
            {
                metrics.ScheduleFired(outcome);
            }

            return due.Count;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The schedule {Name} cannot run and is paused until it is changed: {Error}")]
    private static partial void LogBroken(ILogger logger, string name, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "The schedule {Name} skipped a run, because its previous job is still queued or running")]
    private static partial void LogSkipped(ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A scheduler round failed; it runs again after the poll interval")]
    private static partial void LogTickFailed(ILogger logger, Exception exception);

    private sealed record DueSchedule(Guid Id, string Name, string Cron, string TimeZone, string JobKind, string PayloadJson, OrganizationId? OrganizationId, ProjectId? ProjectId, DateTimeOffset NextRunAt);
}
