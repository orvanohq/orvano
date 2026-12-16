using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// Runs <see cref="DatabaseStartup"/>'s steps at start (spec 0005, "Startup steps"), then marks the database ready.
/// A database off this image's migration path (spec 0095, AC-7) stops the process with exit 1 and a Critical log. A connection problem is retried from step 1 with backoff; anything else logs at
/// <c>Critical</c>, sets the exit code to 1 and stops the process.
/// </summary>
internal sealed partial class DatabaseBootstrapService(
    DatabaseStartup startup,
    DatabaseReadiness readiness,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<DatabaseBootstrapService> logger) : BackgroundService
{
    /// <summary>The advisory lock key: the bytes of <c>ORVANO</c>.</summary>
    public const long LockKey = DatabaseStartup.LockKey;

    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = FirstDelay;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await startup.RunAsync(stoppingToken).ConfigureAwait(false);
                readiness.MarkReady();
                LogReady(logger);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (MigrationPathException exception)
            {
                LogRefusedPath(logger, exception.Message);
                Environment.ExitCode = 1;
                lifetime.StopApplication();
                return;
            }
            catch (Exception exception) when (IsConnectionProblem(exception))
            {
                LogRetry(logger, delay.TotalSeconds, Describe(exception));
            }
#pragma warning disable CA1031 // Every other failure is fatal by design: log it, set the exit code, stop the process.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogFatal(logger, exception);
                Environment.ExitCode = 1;
                lifetime.StopApplication();
                return;
            }

            try
            {
                await Task.Delay(delay, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            delay = delay * 2 > MaxDelay ? MaxDelay : delay * 2;
        }
    }

    /// <summary>
    /// A connection problem: an Npgsql error marked transient (but not a server error), a socket error, or a server
    /// error of class 08, 57P01 (shut down) or 57P03 (starting up, normal on the first boot of the Postgres image).
    /// </summary>
    internal static bool IsConnectionProblem(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case PostgresException postgres:
                    return postgres.SqlState.StartsWith("08", StringComparison.Ordinal)
                        || postgres.SqlState is PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.CannotConnectNow;
                case NpgsqlException { IsTransient: true }:
                case SocketException:
                    return true;
            }
        }

        return false;
    }

    private static string Describe(Exception exception) =>
        exception.InnerException is { } inner ? $"{exception.Message} ({inner.Message})" : exception.Message;

    [LoggerMessage(Level = LogLevel.Information, Message = "The database is ready: logins, migrations and grants are in place")]
    private static partial void LogReady(ILogger logger);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The database startup steps refused this database and orvano is stopping: {Reason}")]
    private static partial void LogRefusedPath(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Postgres is not reachable yet, trying the startup steps again in {Seconds} seconds: {Reason}")]
    private static partial void LogRetry(ILogger logger, double seconds, string reason);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The database startup steps failed and orvano is stopping")]
    private static partial void LogFatal(ILogger logger, Exception exception);
}
