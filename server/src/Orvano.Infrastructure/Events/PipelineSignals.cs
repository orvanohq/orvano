using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Orvano.Contracts;

namespace Orvano.Infrastructure.Events;

/// <summary>The four wake signals of the pipeline (spec 0008, "Wake signals").</summary>
public enum PipelineSignal
{
    /// <summary>A transaction committed an outbox row: the relay may have work.</summary>
    Outbox,

    /// <summary>The relay moved events into the log: consumers and log readers may have work.</summary>
    Events,

    /// <summary>A transaction committed a job that is due now: the job runner may have work.</summary>
    Jobs,

    /// <summary>A transaction changed a schedule: the scheduler may have work.</summary>
    Schedules,
}

/// <summary>
/// The in process wake signals (singleton). Each is a broadcast with a generation number that <see cref="Pulse"/>
/// raises: one pulse wakes every waiter, and a pulse that arrives while a waiter is busy is not lost. A missed pulse
/// costs at most one poll interval, never an event.
/// </summary>
public interface IPipelineSignals
{
    /// <summary>The current generation of a signal. Read it before doing the work a later wait follows.</summary>
    long Generation(PipelineSignal signal);

    /// <summary>Raises the signal's generation and wakes every waiter.</summary>
    void Pulse(PipelineSignal signal);

    /// <summary>
    /// Returns at once when the generation is already above <paramref name="seenGeneration"/>, else when the next pulse
    /// comes or <paramref name="timeout"/> passes. Returns the generation then.
    /// </summary>
    Task<long> WaitAsync(PipelineSignal signal, long seenGeneration, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>The broadcast signals behind <see cref="IPipelineSignals"/>.</summary>
public sealed class PipelineSignals : IPipelineSignals
{
    private readonly Broadcast[] _signals = [new(), new(), new(), new()];

    /// <inheritdoc />
    public long Generation(PipelineSignal signal) => _signals[(int)signal].Generation;

    /// <inheritdoc />
    public void Pulse(PipelineSignal signal) => _signals[(int)signal].Pulse();

    /// <inheritdoc />
    public Task<long> WaitAsync(PipelineSignal signal, long seenGeneration, TimeSpan timeout, CancellationToken cancellationToken) =>
        _signals[(int)signal].WaitAsync(seenGeneration, timeout, cancellationToken);

    private sealed class Broadcast
    {
        private readonly Lock _lock = new();
        private long _generation;
        private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Generation
        {
            get
            {
                lock (_lock)
                {
                    return _generation;
                }
            }
        }

        public void Pulse()
        {
            TaskCompletionSource fired;
            lock (_lock)
            {
                _generation++;
                fired = _next;
                _next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            fired.TrySetResult();
        }

        public async Task<long> WaitAsync(long seenGeneration, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Task next;
            lock (_lock)
            {
                if (_generation > seenGeneration)
                {
                    return _generation;
                }

                next = _next.Task;
            }

            try
            {
                await next.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The poll interval passed: the caller looks for work anyway.
            }

            return Generation;
        }
    }
}

/// <summary>
/// The signals one scope's transaction will pulse once it commits (scoped). The outbox writer, the job queue and the
/// scheduler mark them; the commit points of spec 0006 call <see cref="Flush"/> after a real commit and
/// <see cref="Clear"/> after a rollback. Nothing is marked during a dry run.
/// </summary>
public sealed class CommitSignals(IPipelineSignals signals)
{
    private readonly Lock _lock = new();
    private readonly bool[] _marked = new bool[4];

    /// <summary>Marks a signal to pulse at the next <see cref="Flush"/>.</summary>
    public void Mark(PipelineSignal signal)
    {
        lock (_lock)
        {
            _marked[(int)signal] = true;
        }
    }

    /// <summary>Pulses every marked signal and clears the marks. Call it after a real commit.</summary>
    public void Flush()
    {
        var pulse = new List<PipelineSignal>(4);
        lock (_lock)
        {
            for (var i = 0; i < _marked.Length; i++)
            {
                if (_marked[i])
                {
                    pulse.Add((PipelineSignal)i);
                    _marked[i] = false;
                }
            }
        }

        foreach (var signal in pulse)
        {
            signals.Pulse(signal);
        }
    }

    /// <summary>Drops every mark. Call it after a rollback.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            Array.Clear(_marked);
        }
    }
}

/// <summary>
/// The EF Core commit point's half of the wake signals: flushes after a real commit, clears after a rollback. EF Core
/// still calls <c>TransactionCommitted</c> after the dry run interceptor suppressed the commit, so it checks the dry run
/// itself. Added to every Orvano context by <c>UseOrvano</c>.
/// </summary>
internal sealed class CommitSignalInterceptor(CommitSignals signals, IDryRunContext? dryRun) : DbTransactionInterceptor
{
    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => AfterCommit();

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        AfterCommit();
        return Task.CompletedTask;
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => signals.Clear();

    public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        signals.Clear();
        return Task.CompletedTask;
    }

    private void AfterCommit()
    {
        if (dryRun?.Active == true)
        {
            signals.Clear();
        }
        else
        {
            signals.Flush();
        }
    }
}
