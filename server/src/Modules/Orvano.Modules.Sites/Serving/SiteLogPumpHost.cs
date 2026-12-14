using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Executor;

namespace Orvano.Modules.Sites.Serving;

/// <summary>
/// Runs <see cref="SiteLogPump"/> in the background (spec 0082, AC-12): drains every second while there is output, at once
/// while a drain comes back full, and every 10 seconds while a drain fails. A drain never stops it: every failure except its
/// own stop (an executor that is down, slow or refusing, a connect timeout, a database error, a bug) is logged and retried,
/// because a <see cref="BackgroundService"/> that throws stops the whole host. The warning comes on the first failure of a
/// run and then at most every <see cref="RepeatWarning"/>, with the failure's type only.
/// </summary>
internal sealed partial class SiteLogPumpHost(
    SiteLogPump pump,
    IOptions<ExecutorOptions> executorOptions,
    IOptions<SitesOptions> sitesOptions,
    TimeProvider time,
    ILogger<SiteLogPumpHost> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan Backoff = TimeSpan.FromSeconds(10);

    /// <summary>How often a run of failures warns again.</summary>
    public static readonly TimeSpan RepeatWarning = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrEmpty(executorOptions.Value.BaseUrl) || string.IsNullOrEmpty(sitesOptions.Value.BaseUrl))
        {
            return;
        }

        DateTimeOffset? warnedAt = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = Interval;
            try
            {
                var full = await pump.DrainOnceAsync(stoppingToken).ConfigureAwait(false);
                if (warnedAt is not null)
                {
                    LogRecovered(logger);
                    warnedAt = null;
                }

                if (full)
                {
                    wait = TimeSpan.Zero;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // An HttpClient timeout is a TaskCanceledException that is not ours, so only our own stop ends the loop.
                var now = time.GetUtcNow();
                if (warnedAt is null || now - warnedAt >= RepeatWarning)
                {
                    if (IsExpected(e))
                    {
                        LogUnavailable(logger, e.GetType().Name);
                    }
                    else
                    {
                        LogFailed(logger, e.GetType().Name);
                    }

                    warnedAt = now;
                }

                wait = Backoff;
            }

            if (wait > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(wait, time, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>A failure of the executor or the database, as opposed to a bug in the pump.</summary>
    internal static bool IsExpected(Exception e) =>
        e is ExecutorUnavailableException or HttpRequestException or NpgsqlException or TimeoutException or OperationCanceledException
            or IOException;

    [LoggerMessage(Level = LogLevel.Warning, Message = "The site log pump cannot drain the executor ({Failure}); it tries again every 10 seconds")]
    private static partial void LogUnavailable(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Error, Message = "The site log pump failed ({Failure}); it tries again every 10 seconds")]
    private static partial void LogFailed(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Information, Message = "The site log pump drains the executor again")]
    private static partial void LogRecovered(ILogger logger);
}
