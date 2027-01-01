using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Jobs;

/// <summary>
/// Runs jobs (spec 0008, "The job queue"). Each round reaps jobs whose lease ran out, then claims as many due jobs as
/// there is room for and runs each in its own task and DI scope. A heartbeat renews the leases of this process's runs
/// by <c>(id, lock_token)</c> and cancels a run whose token is no longer current. On a clean stop, running jobs get
/// <c>Jobs:ShutdownGrace</c>; the rest are cancelled, get <see cref="CancelGrace"/> to end, and go back to the queue without losing a try.
/// </summary>
internal sealed partial class JobRunnerService(
    NpgsqlDataSource database,
    JobRegistry registry,
    IServiceScopeFactory scopes,
    IPipelineSignals signals,
    DatabaseReadiness readiness,
    TimeProvider time,
    IOptions<JobsOptions> options,
    JobJitter jitter,
    PipelineMetrics metrics,
    ILogger<JobRunnerService> logger) : BackgroundService
{
    internal const string WorkerStoppedError = "The worker stopped while this job was running.";
    internal static readonly TimeSpan IgnoredCancellationGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a clean stop waits for the runs it cancelled before it puts them back: longer than the 5 seconds a handler
    /// may take to write what it already did, and inside the 10 seconds the host allows after the grace (Program.cs).
    /// </summary>
    internal static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan GaugeInterval = TimeSpan.FromSeconds(15);

    private const string ReapSelect = """
        SELECT id, kind, attempts FROM core.jobs
        WHERE state = 'running' AND locked_until < $1
        ORDER BY locked_until LIMIT 100
        FOR UPDATE SKIP LOCKED
        """;

    private const string Claim = """
        WITH picked AS (
          SELECT j.id
          FROM unnest($1::text[], $2::integer[]) AS k(kind, room)
          CROSS JOIN LATERAL (
            SELECT id, run_at FROM core.jobs
            WHERE state = 'queued' AND kind = k.kind AND run_at <= $3
            ORDER BY run_at, id LIMIT k.room
            FOR UPDATE SKIP LOCKED
          ) j
          ORDER BY j.run_at, j.id
          LIMIT $4
        )
        UPDATE core.jobs j
        SET state = 'running', attempts = j.attempts + 1, locked_by = $5, lock_token = gen_random_uuid(), locked_until = $3 + $6
        FROM picked WHERE j.id = picked.id
        RETURNING j.id, j.kind, j.payload::text, j.organization_id, j.project_id, j.attempts, j.lock_token, j.created_at
        """;

    private const string Heartbeat = """
        UPDATE core.jobs j SET locked_until = $1 + $2
        FROM unnest($3::uuid[], $4::uuid[]) AS r(id, token)
        WHERE j.id = r.id AND j.lock_token = r.token AND j.state = 'running'
        RETURNING j.lock_token
        """;

    private const string Succeed = "DELETE FROM core.jobs WHERE id = $1 AND lock_token = $2";

    private const string Retry = """
        UPDATE core.jobs SET state = 'queued', run_at = $3, last_error = $4, locked_by = NULL, lock_token = NULL, locked_until = NULL
        WHERE id = $1 AND lock_token = $2
        """;

    private const string Kill = """
        UPDATE core.jobs SET state = 'dead', dead_at = $3, last_error = $4, locked_by = NULL, lock_token = NULL, locked_until = NULL
        WHERE id = $1 AND lock_token = $2
        """;

    private const string ReapRetry = """
        UPDATE core.jobs SET state = 'queued', run_at = $2, last_error = $3, locked_by = NULL, lock_token = NULL, locked_until = NULL
        WHERE id = $1
        """;

    private const string ReapKill = """
        UPDATE core.jobs SET state = 'dead', dead_at = $2, last_error = $3, locked_by = NULL, lock_token = NULL, locked_until = NULL
        WHERE id = $1
        """;

    private const string GiveBack = """
        UPDATE core.jobs j
        SET state = 'queued', attempts = j.attempts - 1, run_at = $1, locked_by = NULL, lock_token = NULL, locked_until = NULL
        FROM unnest($2::uuid[], $3::uuid[]) AS r(id, token)
        WHERE j.id = r.id AND j.lock_token = r.token AND j.state = 'running'
        """;

    private const string GaugeQuery = """
        SELECT count(*) FILTER (WHERE state = 'queued' AND run_at <= $1),
               coalesce(extract(epoch FROM $1 - min(run_at) FILTER (WHERE state = 'queued' AND run_at <= $1)), 0)::float8,
               count(*) FILTER (WHERE state = 'dead')
        FROM core.jobs
        """;

    private const string UnknownKinds = "SELECT DISTINCT kind FROM core.jobs WHERE state = 'queued' AND kind <> ALL($1)";

    private readonly ConcurrentDictionary<Guid, RunningJob> _running = new();
    private readonly ConcurrentDictionary<string, bool> _warnedKinds = new(StringComparer.Ordinal);
    private readonly Lock _endedLock = new();
    private TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>This process's worker ID, written as <c>locked_by</c>.</summary>
    internal Guid InstanceId { get; } = Guid.CreateVersion7();

    /// <summary>How many jobs this process runs now.</summary>
    internal int RunningCount => _running.Count;

    private JobsOptions Settings => options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var background = new CancellationTokenSource();
        var heartbeat = LoopAsync(Settings.Lease / 3, HeartbeatOnceAsync, background.Token);
        var gauges = LoopAsync(GaugeInterval, RefreshGaugesOnceAsync, background.Token);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var seen = signals.Generation(PipelineSignal.Jobs);
                Task ended;
                lock (_endedLock)
                {
                    ended = _ended.Task;
                }

                await RoundAsync(stoppingToken).ConfigureAwait(false);
                await Task.WhenAny(signals.WaitAsync(PipelineSignal.Jobs, seen, Settings.PollInterval, stoppingToken), ended).ConfigureAwait(false);
            }
        }
        finally
        {
            await StopRunsAsync().ConfigureAwait(false);
            await background.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(heartbeat, gauges).ConfigureAwait(false);
        }
    }

    /// <summary>A test step: one reap and claim round, then waits for the runs it started to end.</summary>
    internal async Task RunJobsOnceAsync(CancellationToken cancellationToken)
    {
        var started = await RoundAsync(cancellationToken).ConfigureAwait(false);
        await Task.WhenAll(started).ConfigureAwait(false);
    }

    /// <summary>A test step: one round that does not wait for the runs it started.</summary>
    internal Task<IReadOnlyList<Task>> StartJobsOnceAsync(CancellationToken cancellationToken) => RoundAsync(cancellationToken);

    /// <summary>Puts every job whose lease ran out back to the queue, or makes it dead after its last try.</summary>
    internal async Task<int> ReapOnceAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var expired = new List<(Guid Id, string Kind, int Attempts)>();
        await using (var select = new NpgsqlCommand(ReapSelect, connection, transaction))
        {
            select.Parameters.Add(Time(now));
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                expired.Add((reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2)));
            }
        }

        foreach (var (id, kind, attempts) in expired)
        {
            var known = registry.TryGet(kind, out var registration);
            var dead = known && attempts >= registration.Definition.Options.MaxAttempts;
            await using var update = new NpgsqlCommand(dead ? ReapKill : ReapRetry, connection, transaction);
            update.Parameters.Add(Uuid(id));
            update.Parameters.Add(Time(dead || !known ? now : now + Wait(registration.Definition.Options, attempts)));
            update.Parameters.Add(Text(WorkerStoppedError));
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (dead)
            {
                LogDead(logger, JobId.From(id), kind, attempts, WorkerStoppedError);
                metrics.JobFinished(kind, "dead", TimeSpan.Zero);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return expired.Count;
    }

    /// <summary>Renews the leases of this process's runs, and cancels each run whose token is no longer current.</summary>
    internal async Task HeartbeatOnceAsync(CancellationToken cancellationToken)
    {
        var runs = _running.Values.Where(r => !r.LeaseLost).ToList();
        if (runs.Count == 0)
        {
            return;
        }

        var renewed = new HashSet<Guid>();
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var command = new NpgsqlCommand(Heartbeat, connection))
        {
            command.Parameters.Add(Time(time.GetUtcNow()));
            command.Parameters.Add(new NpgsqlParameter { Value = Settings.Lease, NpgsqlDbType = NpgsqlDbType.Interval });
            command.Parameters.Add(Uuids(runs.Select(r => r.Job.Id)));
            command.Parameters.Add(Uuids(runs.Select(r => r.Job.LockToken)));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                renewed.Add(reader.GetGuid(0));
            }
        }

        foreach (var run in runs.Where(r => !renewed.Contains(r.Job.LockToken) && _running.ContainsKey(r.Job.LockToken)))
        {
            run.LeaseLost = true;
            run.Cancel();
            LogLeaseLost(logger, JobId.From(run.Job.Id), run.Job.Kind);
        }
    }

    /// <summary>Refreshes the job gauges, and warns once per process about each queued kind nobody here can run.</summary>
    internal async Task RefreshGaugesOnceAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var command = new NpgsqlCommand(GaugeQuery, connection))
        {
            command.Parameters.Add(Time(now));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                metrics.Gauges(reader.GetInt64(0), reader.GetDouble(1), reader.GetInt64(2));
            }
        }

        await using (var command = new NpgsqlCommand(UnknownKinds, connection))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = registry.Kinds.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var kind = reader.GetString(0);
                if (_warnedKinds.TryAdd(kind, true))
                {
                    LogUnknownKind(logger, kind);
                }
            }
        }
    }

    private async Task<IReadOnlyList<Task>> RoundAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ReapOnceAsync(cancellationToken).ConfigureAwait(false);
            return await ClaimAndStartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogRoundFailed(logger, exception);
            return [];
        }
    }

    private async Task<IReadOnlyList<Task>> ClaimAndStartAsync(CancellationToken cancellationToken)
    {
        var free = Settings.Concurrency - _running.Count;
        if (free <= 0)
        {
            return [];
        }

        var perKind = _running.Values.GroupBy(r => r.Job.Kind, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var kinds = new List<string>();
        var rooms = new List<int>();
        foreach (var kind in registry.Kinds)
        {
            registry.TryGet(kind, out var registration);

            // free already leaves out every running job, so only a cap counts the kind's own running ones.
            var room = registration.Definition.Options.MaxConcurrency is { } cap ? Math.Min(free, cap - perKind.GetValueOrDefault(kind)) : free;
            if (room > 0)
            {
                kinds.Add(kind);
                rooms.Add(room);
            }
        }

        if (kinds.Count == 0)
        {
            return [];
        }

        var claimed = new List<ClaimedJob>();
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var command = new NpgsqlCommand(Claim, connection))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = kinds.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            command.Parameters.Add(new NpgsqlParameter { Value = rooms.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
            command.Parameters.Add(Time(time.GetUtcNow()));
            command.Parameters.Add(new NpgsqlParameter { Value = free, NpgsqlDbType = NpgsqlDbType.Integer });
            command.Parameters.Add(Uuid(InstanceId));
            command.Parameters.Add(new NpgsqlParameter { Value = Settings.Lease, NpgsqlDbType = NpgsqlDbType.Interval });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                claimed.Add(new ClaimedJob(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetGuid(3),
                    reader.IsDBNull(4) ? null : reader.GetGuid(4),
                    reader.GetInt32(5),
                    reader.GetGuid(6),
                    reader.GetFieldValue<DateTimeOffset>(7)));
            }
        }

        var started = new List<Task>(claimed.Count);
        foreach (var job in claimed)
        {
            registry.TryGet(job.Kind, out var registration);
            var run = new RunningJob(job, registration);
            _running[job.LockToken] = run;
            run.Task = Task.Run(() => RunAsync(run), CancellationToken.None);
            started.Add(run.Task);
        }

        return started;
    }

    private async Task RunAsync(RunningJob run)
    {
        var options = run.Registration.Definition.Options;
        var started = Stopwatch.GetTimestamp();
        try
        {
            var handler = Task.Run(() => InvokeAsync(run), CancellationToken.None);
            using var timeoutTimer = new CancellationTokenSource();
            var timeout = Task.Delay(options.Timeout, timeoutTimer.Token);

            Exception? error = null;
            var timedOut = false;
            if (await Task.WhenAny(handler, timeout).ConfigureAwait(false) == timeout)
            {
                timedOut = true;
                run.Cancel();
                if (await Task.WhenAny(handler, Task.Delay(IgnoredCancellationGrace, CancellationToken.None)).ConfigureAwait(false) != handler)
                {
                    LogIgnoredCancellation(logger, JobId.From(run.Job.Id), run.Job.Kind);
                    _ = handler.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                }
                else
                {
                    _ = handler.Exception;
                }
            }
            else
            {
                await timeoutTimer.CancelAsync().ConfigureAwait(false);
                try
                {
                    await handler.ConfigureAwait(false);
                }
#pragma warning disable CA1031 // A handler may throw anything; every exception is a failed try.
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    error = exception;
                }
            }

            if (run.LeaseLost || (run.Stopping && (error is not null || timedOut)))
            {
                // The lease was taken over, or the clean stop puts this job back: write nothing.
                return;
            }

            await FinishAsync(run, timedOut ? new JobTimeoutException(options.Timeout) : error, Stopwatch.GetElapsedTime(started)).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A failed finish must never crash the runner; the lease runs out and the reaper retries.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogFinishFailed(logger, exception, JobId.From(run.Job.Id), run.Job.Kind);
        }
        finally
        {
            _running.TryRemove(run.Job.LockToken, out _);
            run.Dispose();
            TaskCompletionSource ended;
            lock (_endedLock)
            {
                (ended, _ended) = (_ended, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            }

            ended.TrySetResult();
        }
    }

    private async Task InvokeAsync(RunningJob run)
    {
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(
                Actor.System,
                run.Job.OrganizationId is { } organization ? OrganizationId.From(organization) : null,
                run.Job.ProjectId is { } project ? ProjectId.From(project) : null);
            await run.Registration.Invoke(scope.ServiceProvider, run.Job, run.Token).ConfigureAwait(false);
        }
    }

    private async Task FinishAsync(RunningJob run, Exception? error, TimeSpan duration)
    {
        var job = run.Job;
        var options = run.Registration.Definition.Options;
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false);

        string outcome;
        NpgsqlCommand command;
        string? lastError = null;
        if (error is null)
        {
            outcome = "succeeded";
            command = new NpgsqlCommand(Succeed, connection);
            command.Parameters.Add(Uuid(job.Id));
            command.Parameters.Add(Uuid(job.LockToken));
        }
        else
        {
            lastError = error is JobTimeoutException ? error.Message : Describe(error);
            var dead = error is PermanentJobException or JobPayloadException || job.Attempts >= options.MaxAttempts;
            outcome = dead ? "dead" : "retried";
            command = new NpgsqlCommand(dead ? Kill : Retry, connection);
            command.Parameters.Add(Uuid(job.Id));
            command.Parameters.Add(Uuid(job.LockToken));
            command.Parameters.Add(Time(dead ? now : now + (error is JobRetryException retry ? retry.Delay : Wait(options, job.Attempts))));
            command.Parameters.Add(Text(lastError));
        }

        int changed;
        await using (command)
        {
            changed = await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }

        if (changed == 0)
        {
            LogLeaseLost(logger, JobId.From(job.Id), job.Kind);
            return;
        }

        metrics.JobFinished(job.Kind, outcome, duration);
        if (outcome == "dead")
        {
            LogDead(logger, JobId.From(job.Id), job.Kind, job.Attempts, lastError!);
        }
        else if (outcome == "retried")
        {
            LogRetried(logger, error, JobId.From(job.Id), job.Kind, job.Attempts);
        }
    }

    // Clean stop: wait the grace for running jobs, cancel the rest, give those a moment to end, then put back without
    // losing a try every one that did not end well. One that did has deleted its row, so the lock token matches nothing.
    private async Task StopRunsAsync()
    {
        var tasks = _running.Values.Select(r => r.Task).OfType<Task>().ToArray();
        if (tasks.Length == 0)
        {
            return;
        }

        await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(Settings.ShutdownGrace, CancellationToken.None)).ConfigureAwait(false);
        var remaining = _running.Values.ToList();
        if (remaining.Count == 0)
        {
            return;
        }

        foreach (var run in remaining)
        {
            run.Stopping = true;
            run.Cancel();
        }

        await Task.WhenAny(Task.WhenAll(remaining.Select(r => r.Task).OfType<Task>()), Task.Delay(CancelGrace, CancellationToken.None)).ConfigureAwait(false);
        try
        {
            await using var connection = await database.OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(GiveBack, connection);
            command.Parameters.Add(Time(time.GetUtcNow()));
            command.Parameters.Add(Uuids(remaining.Select(r => r.Job.Id)));
            command.Parameters.Add(Uuids(remaining.Select(r => r.Job.LockToken)));
            var given = await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            LogGivenBack(logger, given);
        }
        catch (NpgsqlException exception)
        {
            // Their leases run out and the reaper of the next host puts them back, with the try counted.
            LogGiveBackFailed(logger, exception);
        }
    }

    private async Task LoopAsync(TimeSpan interval, Func<CancellationToken, Task> step, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                await step(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogRoundFailed(logger, exception);
            }
        }
    }

    private TimeSpan Wait(JobOptions jobOptions, int attempts) => jobOptions.RetryDelay(attempts) * jitter.Next();

    /// <summary>The type and message, at most 2,000 characters, always text Postgres can store: no NUL and no half of a surrogate pair.</summary>
    internal static string Describe(Exception error)
    {
        var text = $"{error.GetType().FullName}: {error.Message}".Replace('\0', '\uFFFD');
        if (text.Length > 2000)
        {
            text = text[..(char.IsHighSurrogate(text[1999]) ? 1999 : 2000)];
        }

        // Encoding replaces a half that was already in the message.
        return Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));
    }

    private static NpgsqlParameter Uuid(Guid value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Uuid };

    private static NpgsqlParameter Uuids(IEnumerable<Guid> values) => new() { Value = values.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid };

    private static NpgsqlParameter Text(string value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Text };

    private static NpgsqlParameter Time(DateTimeOffset value) => new() { Value = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };

    [LoggerMessage(Level = LogLevel.Error, Message = "The job {JobId} of kind {Kind} is dead after {Attempts} tries: {Error}")]
    private static partial void LogDead(ILogger logger, JobId jobId, string kind, int attempts, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The job {JobId} of kind {Kind} failed on try {Attempts} and will be tried again")]
    private static partial void LogRetried(ILogger logger, Exception? exception, JobId jobId, string kind, int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The job {JobId} of kind {Kind} lost its lease, so this run writes nothing")]
    private static partial void LogLeaseLost(ILogger logger, JobId jobId, string kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The handler of job {JobId} of kind {Kind} ignored its cancellation after the timeout; its slot is freed")]
    private static partial void LogIgnoredCancellation(ILogger logger, JobId jobId, string kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Queued jobs of kind {Kind} wait, because no handler for it is registered in this process")]
    private static partial void LogUnknownKind(ILogger logger, string kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A job runner round failed; it runs again at the next interval")]
    private static partial void LogRoundFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Recording the end of job {JobId} of kind {Kind} failed; its lease runs out and it is tried again")]
    private static partial void LogFinishFailed(ILogger logger, Exception exception, JobId jobId, string kind);

    [LoggerMessage(Level = LogLevel.Information, Message = "Put {Count} running jobs back in the queue on stop")]
    private static partial void LogGivenBack(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Putting running jobs back on stop failed; their leases run out instead")]
    private static partial void LogGiveBackFailed(ILogger logger, Exception exception);

    private sealed class RunningJob(ClaimedJob job, JobRegistration registration) : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();

        public ClaimedJob Job { get; } = job;

        public JobRegistration Registration { get; } = registration;

        public CancellationToken Token => _cancellation.Token;

        public Task? Task { get; set; }

        public volatile bool LeaseLost;

        public volatile bool Stopping;

        public void Cancel()
        {
            try
            {
                _cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The run already ended.
            }
        }

        public void Dispose() => _cancellation.Dispose();
    }
}

/// <summary>A try ran past its kind's timeout.</summary>
internal sealed class JobTimeoutException(TimeSpan timeout) : Exception($"The job ran longer than its timeout of {timeout}.");
