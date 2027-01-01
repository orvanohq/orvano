using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Contracts;

namespace Orvano.Infrastructure.Setup;

/// <summary>
/// Runs the setup check (spec 0091, AC-2 and AC-3): every source at once, each in its own scope under
/// <c>Setup:Checks:TimeoutSeconds</c>, then the eight results in the fixed order. It keeps the last finished run in
/// memory, reuses it while it is younger than the caller's <c>max_age</c> (15 seconds at most when it holds a
/// <c>check_failed</c>), lets callers join a run that is going, and starts a run at most once every
/// <c>Setup:Checks:MinIntervalSeconds</c>. Nothing is stored.
/// </summary>
internal sealed partial class SetupChecks(
    IEnumerable<SetupCheckSource> sources,
    IServiceScopeFactory scopes,
    IOptions<SetupCheckOptions> options,
    TimeProvider time,
    ILogger<SetupChecks> logger)
{
    /// <summary>The longest a run holding a <c>check_failed</c> is reused, whatever <c>max_age</c> says.</summary>
    public static readonly TimeSpan FailedRunReuse = TimeSpan.FromSeconds(15);

    private readonly IReadOnlyList<SetupCheckSource> _sources = [.. sources];
    private readonly Lock _gate = new();
    private SetupCheckRun? _last;
    private Task<SetupCheckRun>? _running;
    private DateTimeOffset? _lastStarted;

    /// <summary>
    /// Stops startup unless the registered sources answer the eight IDs exactly once each, naming the missing or doubled
    /// ID (spec 0091, "Feature design").
    /// </summary>
    public static void CheckCoverage(IEnumerable<SetupCheckSource> sources)
    {
        var seen = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            foreach (var id in source.Ids)
            {
                if (!SetupCheckIds.All.Contains(id))
                {
                    throw new InvalidOperationException($"The setup check source {source.Type.Name} names '{id}', which is not a setup check ID.");
                }

                if (!seen.TryAdd(id, source.Type))
                {
                    throw new InvalidOperationException(
                        $"The setup check '{id}' is answered by both {seen[id].Name} and {source.Type.Name}; register exactly one source per ID.");
                }
            }
        }

        var missing = SetupCheckIds.All.Where(id => !seen.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException($"No setup check source answers {string.Join(", ", missing)}; register one with AddSetupCheck.");
        }
    }

    /// <summary>The newest run no older than <paramref name="maxAge"/>, or a new one.</summary>
    public Task<SetupCheckRun> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken)
    {
        Task<SetupCheckRun> run;
        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (_last is { } last)
            {
                var limit = last.HasCheckFailed && maxAge > FailedRunReuse ? FailedRunReuse : maxAge;
                if (now - last.CheckedAt < limit)
                {
                    return Task.FromResult(last);
                }
            }

            if (_running is null && _last is not null && _lastStarted is { } started
                && now - started < TimeSpan.FromSeconds(options.Value.MinIntervalSeconds))
            {
                return Task.FromResult(_last);
            }

            if (_running is null)
            {
                _lastStarted = now;

                // Task.Run keeps the run off this lock; no caller's token cancels a run the others share.
                _running = Task.Run(RunAndRecordAsync, CancellationToken.None);
            }

            run = _running;
        }

        return run.WaitAsync(cancellationToken);
    }

    private async Task<SetupCheckRun> RunAndRecordAsync()
    {
        try
        {
            var run = await RunAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _last = run;
            }

            return run;
        }
        finally
        {
            lock (_gate)
            {
                _running = null;
            }
        }
    }

    private async Task<SetupCheckRun> RunAsync()
    {
        var timeout = TimeSpan.FromSeconds(options.Value.TimeoutSeconds);
        var parts = await Task.WhenAll(_sources.Select(source => RunSourceAsync(source, timeout))).ConfigureAwait(false);
        var byId = parts.SelectMany(part => part).ToDictionary(result => result.Id, StringComparer.Ordinal);
        var checks = SetupCheckIds.All.Select(id => byId.TryGetValue(id, out var result) ? result : SetupCheckResult.Failed(id)).ToList();
        return new SetupCheckRun(time.GetUtcNow(), checks);
    }

    private async Task<IReadOnlyList<SetupCheckResult>> RunSourceAsync(SetupCheckSource source, TimeSpan timeout)
    {
        var cancel = new CancellationTokenSource(timeout, time);
        var scope = scopes.CreateAsyncScope();
        Task<IReadOnlyList<SetupCheckResult>>? work = null;
        try
        {
            var check = (ISetupCheck)scope.ServiceProvider.GetRequiredService(source.Type);

            // The source should stop at its token, but the answer never waits past the timeout even if it does not.
            work = Task.Run(() => check.RunAsync(cancel.Token), CancellationToken.None);
            var results = await work.WaitAsync(timeout, time).ConfigureAwait(false);
            if (results.Count != source.Ids.Count || !source.Ids.All(id => results.Count(result => result.Id == id) == 1)
                || results.Any(result => result.Status == SetupCheckStatus.Optional && result.Required))
            {
                LogWrongAnswer(logger, source.Type.Name, string.Join(",", source.Ids));
                return Failed(source);
            }

            return results;
        }
        catch (Exception exception)
        {
            LogFailed(logger, string.Join(",", source.Ids), exception.GetType().Name);
            return Failed(source);
        }
        finally
        {
            if (work is null || work.IsCompleted)
            {
                await ReleaseAsync(source, scope, cancel).ConfigureAwait(false);
            }
            else
            {
                // A source that ignored its token keeps its scope until it ends, so it never runs on disposed services.
                _ = DisposeAfterAsync(source, work, scope, cancel);
            }
        }
    }

    // Observes an abandoned source's end (its answer was already check_failed), then frees its scope.
    private async Task DisposeAfterAsync(SetupCheckSource source, Task work, AsyncServiceScope scope, CancellationTokenSource cancel)
    {
        try
        {
            await work.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Logged once already as check_failed; a late failure says nothing new.
        }
        finally
        {
            await ReleaseAsync(source, scope, cancel).ConfigureAwait(false);
        }
    }

    // Never throws: a service that fails to dispose must not cost this source or the others their answer.
    private async Task ReleaseAsync(SetupCheckSource source, AsyncServiceScope scope, CancellationTokenSource cancel)
    {
        try
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogReleaseFailed(logger, string.Join(",", source.Ids), exception.GetType().Name);
        }
        finally
        {
            cancel.Dispose();
        }
    }

    private static List<SetupCheckResult> Failed(SetupCheckSource source) => [.. source.Ids.Select(SetupCheckResult.Failed)];

    // Only the IDs and the exception's type: its message can hold a host, an address or a server's answer (AC-2, AC-4).
    [LoggerMessage(Level = LogLevel.Warning, Message = "The setup checks {Ids} did not finish: {ExceptionType}")]
    private static partial void LogFailed(ILogger logger, string ids, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The services of the setup checks {Ids} did not dispose: {ExceptionType}")]
    private static partial void LogReleaseFailed(ILogger logger, string ids, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The setup check source {Source} answered other checks than its IDs {Ids}")]
    private static partial void LogWrongAnswer(ILogger logger, string source, string ids);
}

/// <summary>One finished run: when it finished and the eight results in order.</summary>
internal sealed record SetupCheckRun(DateTimeOffset CheckedAt, IReadOnlyList<SetupCheckResult> Checks)
{
    public bool HasCheckFailed { get; } = Checks.Any(check => check.Reason == SetupCheckIds.CheckFailed);
}
