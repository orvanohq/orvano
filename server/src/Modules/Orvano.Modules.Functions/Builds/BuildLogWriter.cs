using System.Data.Common;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Builds;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Functions.Builds;

/// <summary>
/// One build job's database side (spec 0055, AC-8): buffers the executor's lines and writes them in batches at least
/// every 250 milliseconds or 500 lines, each batch under the build row lock and only while the build is active, then
/// wakes waiting readers after the commit. Every transaction of the job goes through <c>LockedAsync</c>, so the
/// final status and the last batch commit together. When the build is no longer active (canceled, deleted) it cancels
/// <see cref="Stopped"/>, which ends the executor call.
/// </summary>
internal sealed partial class BuildLogWriter : IAsyncDisposable
{
    public const int BatchLines = 500;

    public static readonly TimeSpan BatchInterval = TimeSpan.FromMilliseconds(250);

    public static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(1);

    private readonly FunctionsDbContext _db;
    private readonly IProjectDirectory _projects;
    private readonly BuildLogSignals<BuildId> _signals;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly long _maxLogBytes;
    private readonly ProjectId _projectId;
    private readonly BuildId _buildId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _bufferGate = new();
    private readonly CancellationTokenSource _stopped = new();
    private readonly CancellationTokenSource _loopStop = new();
    private List<PendingLine> _pending = [];
    private Task? _loop;
    private DateTimeOffset _lastCheck;
    private int _ownPulses;

    public BuildLogWriter(FunctionsDbContext db, IProjectDirectory projects, BuildLogSignals<BuildId> signals, TimeProvider time, ILogger logger,
        long maxLogBytes, ProjectId projectId, BuildId buildId)
    {
        _db = db;
        _projects = projects;
        _signals = signals;
        _time = time;
        _logger = logger;
        _maxLogBytes = maxLogBytes;
        _projectId = projectId;
        _buildId = buildId;
        _lastCheck = time.GetUtcNow();
    }

    /// <summary>Cancelled once a transaction finds the build gone or no longer active.</summary>
    public CancellationToken Stopped => _stopped.Token;

    public bool IsStopped => _stopped.IsCancellationRequested;

    /// <summary>Buffers one executor log line; a full batch wakes the loop.</summary>
    public void Append(SandboxBuildLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        Add(new PendingLine(BuildLogSources.Of(line.Stream), line.Line ?? ""));
    }

    /// <summary>Buffers one of Orvano's own <c>system</c> lines.</summary>
    public void AppendSystem(string text) => Add(new PendingLine(FunctionBuildLogSource.System, text));

    /// <summary>Starts the batch loop.</summary>
    public void Start() => _loop ??= RunAsync(_loopStop.Token);

    /// <summary>
    /// Runs <paramref name="work"/> in one transaction that holds the project, sets the wall, locks the build row, and
    /// first stores the buffered lines while the build is active. <paramref name="work"/> gets the build as it stands after
    /// those lines (null when gone).
    /// </summary>
    public Task<T> LockedAsync<T>(Func<NpgsqlConnection, NpgsqlTransaction, BuildRow?, Task<T>> work, CancellationToken cancellationToken) =>
        LockedAsync(null, work, cancellationToken);

    /// <summary>
    /// As <see cref="LockedAsync{T}(Func{NpgsqlConnection, NpgsqlTransaction, BuildRow?, Task{T}}, CancellationToken)"/>, but
    /// first locks the function row (<c>FOR UPDATE</c>) when <paramref name="lockFunction"/> is given, so the deployment
    /// step (spec 0060, AC-2) takes the function's lock before the build's, in the order a function delete takes them.
    /// </summary>
    public async Task<T> LockedAsync<T>(FunctionId? lockFunction, Func<NpgsqlConnection, NpgsqlTransaction, BuildRow?, Task<T>> work,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var pending = Take();
            var wrote = false;
            T result;
            try
            {
                await using (var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
                {
                    var (connection, raw) = FunctionsSql.Raw(_db, transaction);
                    BuildRow? build = null;
                    if (await _projects.HoldAsync(connection, raw, _projectId, cancellationToken).ConfigureAwait(false))
                    {
                        await FunctionsSql.UseProjectAsync(connection, raw, _projectId, cancellationToken).ConfigureAwait(false);
                        if (lockFunction is { } functionId)
                        {
                            await using var lockRow = FunctionsSql.Command("SELECT 1 FROM functions.functions WHERE id = $1 FOR UPDATE", connection, raw,
                                FunctionsSql.Uuid(functionId.Value));
                            await lockRow.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                        }

                        build = await BuildStore.FindAsync(connection, raw, _projectId, _buildId, null, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
                    }

                    if (build is { IsActive: true })
                    {
                        if (pending.Count > 0)
                        {
                            var before = build.LogLines;
                            build = await BuildLogs.AppendAsync(connection, raw, build, pending, _maxLogBytes, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
                            wrote = build.LogLines != before;
                        }
                    }
                    else
                    {
                        _stopped.Cancel();
                    }

                    result = await work(connection, raw, build).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                // The batch was not stored (an answer lost after the commit may repeat its lines, never drop them): it waits for the next one.
                PutBack(pending);
                throw;
            }

            _lastCheck = _time.GetUtcNow();
            if (wrote)
            {
                Interlocked.Increment(ref _ownPulses);
                _signals.Pulse(_buildId);
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _loopStop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopped.
            }
        }

        _loopStop.Dispose();
        _stopped.Dispose();
        _gate.Dispose();
    }

    private void Add(PendingLine line)
    {
        lock (_bufferGate)
        {
            _pending.Add(line);
        }
    }

    private List<PendingLine> Take()
    {
        lock (_bufferGate)
        {
            var taken = _pending;
            _pending = [];
            return taken;
        }
    }

    private void PutBack(List<PendingLine> taken)
    {
        lock (_bufferGate)
        {
            _pending.InsertRange(0, taken);
        }
    }

    private int PendingCount()
    {
        lock (_bufferGate)
        {
            return _pending.Count;
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        // A cancel or a delete in this process pulses the build after its commit: check the status at once, so the
        // executor call stops within a second (AC-9). Another process's cancel shows at the next status check.
        var pulse = _signals.Watch(_buildId);
        try
        {
            var next = _time.GetUtcNow() + BatchInterval;
            while (!cancellationToken.IsCancellationRequested)
            {
                // Wake at the next batch mark, or earlier when a full batch waits or the build was pulsed.
                while (PendingCount() < BatchLines && _time.GetUtcNow() < next && !pulse.IsCompleted)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(25), _time, cancellationToken).ConfigureAwait(false);
                }

                var check = false;
                if (pulse.IsCompleted)
                {
                    // Our own batches pulse too; only another writer's pulse needs a check.
                    check = Interlocked.Exchange(ref _ownPulses, 0) == 0;
                    _signals.Unwatch(_buildId);
                    pulse = _signals.Watch(_buildId);
                }

                next = _time.GetUtcNow() + BatchInterval;
                if (check || PendingCount() > 0 || _time.GetUtcNow() - _lastCheck >= StatusInterval)
                {
                    try
                    {
                        await LockedAsync((_, _, _) => Task.FromResult(true), cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is DbException || exception.InnerException is DbException)
                    {
                        // The next batch stores the lines; the build goes on, and a cancel still shows.
                        LogBatchFailed(_logger, _projectId, _buildId, exception.GetType().Name);
                        await Task.Delay(BatchInterval, _time, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            _signals.Unwatch(_buildId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A batch of log lines of build {BuildId} in project {ProjectId} was not stored ({Error}); it is tried again")]
    private static partial void LogBatchFailed(ILogger logger, ProjectId projectId, BuildId buildId, string error);
}
