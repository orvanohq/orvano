using System.Data.Common;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Builds;
using Orvano.Modules.Sites.Deployments;
using Orvano.Modules.Sites.Persistence;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Sites.Builds;

/// <summary>
/// One site build job's database side (spec 0082, AC-7, as spec 0055 AC-8): buffers the executor's lines and writes them
/// in batches at least every 250 milliseconds or 500 lines, each batch under the deployment row lock and only while the
/// build is active, then wakes waiting readers after the commit. Every transaction of the job goes through
/// <c>LockedAsync</c>, so the final status and the last batch commit together. When the deployment is gone (its site was
/// deleted) or no longer active it cancels <see cref="Stopped"/>, which ends the executor call.
/// </summary>
internal sealed partial class SiteBuildLogWriter : IAsyncDisposable
{
    public const int BatchLines = 500;

    public static readonly TimeSpan BatchInterval = TimeSpan.FromMilliseconds(250);

    public static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(1);

    private readonly SitesDbContext _db;
    private readonly IProjectDirectory _projects;
    private readonly BuildLogSignals<SiteDeploymentId> _signals;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly long _maxLogBytes;
    private readonly ProjectId _projectId;
    private readonly SiteDeploymentId _deploymentId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _bufferGate = new();
    private readonly CancellationTokenSource _stopped = new();
    private readonly CancellationTokenSource _loopStop = new();
    private List<PendingSiteLine> _pending = [];
    private Task? _loop;
    private DateTimeOffset _lastCheck;
    private int _ownPulses;

    public SiteBuildLogWriter(SitesDbContext db, IProjectDirectory projects, BuildLogSignals<SiteDeploymentId> signals, TimeProvider time, ILogger logger,
        long maxLogBytes, ProjectId projectId, SiteDeploymentId deploymentId)
    {
        _db = db;
        _projects = projects;
        _signals = signals;
        _time = time;
        _logger = logger;
        _maxLogBytes = maxLogBytes;
        _projectId = projectId;
        _deploymentId = deploymentId;
        _lastCheck = time.GetUtcNow();
    }

    /// <summary>Cancelled once a transaction finds the deployment gone or no longer active.</summary>
    public CancellationToken Stopped => _stopped.Token;

    public bool IsStopped => _stopped.IsCancellationRequested;

    /// <summary>Whether the last transaction found the deployment gone (not merely final).</summary>
    public bool Gone { get; private set; }

    public void Append(SandboxBuildLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        Add(new PendingSiteLine(SiteBuildLogs.SourceOf(line.Stream), line.Line ?? ""));
    }

    public void AppendSystem(string text) => Add(new PendingSiteLine(FunctionBuildLogSource.System, text));

    public void Start() => _loop ??= RunAsync(_loopStop.Token);

    /// <summary>
    /// Runs <paramref name="work"/> in one transaction that holds the project, sets the wall, locks the site row first when
    /// <paramref name="lockSite"/> is given (AC-5's order: site, then deployment), locks the deployment row, and first
    /// stores the buffered lines while the build is active. <paramref name="work"/> gets the deployment after those lines (null when gone).
    /// </summary>
    public async Task<T> LockedAsync<T>(SiteId? lockSite, Func<NpgsqlConnection, NpgsqlTransaction, DeploymentRow?, Task<T>> work,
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
                    var (connection, raw) = SitesSql.Raw(_db, transaction);
                    DeploymentRow? deployment = null;
                    if (await _projects.HoldAsync(connection, raw, _projectId, cancellationToken).ConfigureAwait(false))
                    {
                        await SitesSql.UseProjectAsync(connection, raw, _projectId, cancellationToken).ConfigureAwait(false);
                        if (lockSite is { } siteId)
                        {
                            await using var lockRow = SitesSql.Command("SELECT 1 FROM sites.sites WHERE id = $1 FOR UPDATE", connection, raw, SitesSql.Uuid(siteId.Value));
                            await lockRow.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                        }

                        deployment = await DeploymentStore.FindInProjectAsync(connection, raw, _projectId, _deploymentId, cancellationToken, "FOR UPDATE")
                            .ConfigureAwait(false);
                    }

                    Gone = deployment is null;
                    if (deployment is { IsActive: true })
                    {
                        if (pending.Count > 0)
                        {
                            var before = deployment.LogLines;
                            deployment = await SiteBuildLogs.AppendAsync(connection, raw, deployment, pending, _maxLogBytes, _time.GetUtcNow(), cancellationToken)
                                .ConfigureAwait(false);
                            wrote = deployment.LogLines != before;
                        }
                    }
                    else
                    {
                        _stopped.Cancel();
                    }

                    result = await work(connection, raw, deployment).ConfigureAwait(false);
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
                _signals.Pulse(_deploymentId);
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

    private void Add(PendingSiteLine line)
    {
        lock (_bufferGate)
        {
            _pending.Add(line);
        }
    }

    private List<PendingSiteLine> Take()
    {
        lock (_bufferGate)
        {
            var taken = _pending;
            _pending = [];
            return taken;
        }
    }

    private void PutBack(List<PendingSiteLine> taken)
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
        var pulse = _signals.Watch(_deploymentId);
        try
        {
            var next = _time.GetUtcNow() + BatchInterval;
            while (!cancellationToken.IsCancellationRequested)
            {
                while (PendingCount() < BatchLines && _time.GetUtcNow() < next && !pulse.IsCompleted)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(25), _time, cancellationToken).ConfigureAwait(false);
                }

                var check = false;
                if (pulse.IsCompleted)
                {
                    check = Interlocked.Exchange(ref _ownPulses, 0) == 0;
                    _signals.Unwatch(_deploymentId);
                    pulse = _signals.Watch(_deploymentId);
                }

                next = _time.GetUtcNow() + BatchInterval;
                if (check || PendingCount() > 0 || _time.GetUtcNow() - _lastCheck >= StatusInterval)
                {
                    try
                    {
                        await LockedAsync<bool>(null, (_, _, _) => Task.FromResult(true), cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is DbException || exception.InnerException is DbException)
                    {
                        // The next batch stores the lines; the build goes on, and a cancel still shows.
                        LogBatchFailed(_logger, _projectId, _deploymentId, exception.GetType().Name);
                        await Task.Delay(BatchInterval, _time, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            _signals.Unwatch(_deploymentId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A batch of log lines of site deployment {DeploymentId} in project {ProjectId} was not stored ({Error}); it is tried again")]
    private static partial void LogBatchFailed(ILogger logger, ProjectId projectId, SiteDeploymentId deploymentId, string error);
}
