using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// The database startup steps (spec 0005, "Startup steps"), run in order while holding one advisory lock: ensure the
/// app login, harden the database, migrate <c>core</c> then each module, apply grants, ensure the <c>orvano_rls</c> permission functions (spec 0030), run each module's startup task,
/// then mark the database ready. A connection problem is retried from step 1 with backoff; anything else logs at
/// <c>Critical</c>, sets the exit code to 1 and stops the process.
/// </summary>
internal sealed partial class DatabaseBootstrapService(
    OwnerDataSource owner,
    AppLoginEnsurer appLogin,
    MigrationRunner migrations,
    DatabaseSchemaRegistry registry,
    DatabaseReadiness readiness,
    IServiceProvider services,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<DatabaseBootstrapService> logger) : BackgroundService
{
    /// <summary>The advisory lock key: the bytes of <c>ORVANO</c>.</summary>
    public const long LockKey = 87215053033039;

    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = FirstDelay;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunStepsAsync(stoppingToken).ConfigureAwait(false);
                readiness.MarkReady();
                LogReady(logger);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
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

    private async Task RunStepsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await owner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, $"SELECT pg_advisory_lock({LockKey})", cancellationToken).ConfigureAwait(false);

        await appLogin.EnsureAsync(connection, cancellationToken).ConfigureAwait(false);
        await DatabaseGrants.HardenAsync(connection, owner.Logins, cancellationToken).ConfigureAwait(false);
        await migrations.RunAsync(connection, cancellationToken).ConfigureAwait(false);
        await DatabaseGrants.ApplyAsync(connection, owner.Logins, registry.Registrations, cancellationToken).ConfigureAwait(false);
        await Permissions.RlsRuntime.EnsureAsync(connection, owner.Logins, cancellationToken).ConfigureAwait(false);
        LogRlsRuntime(logger);

        foreach (var registration in registry.Registrations)
        {
            if (registration.StartupTask is { } task)
            {
                var scope = services.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    await task(scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        await ExecuteAsync(connection, $"SELECT pg_advisory_unlock({LockKey})", cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "The permission functions in orvano_rls are in place")]
    private static partial void LogRlsRuntime(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Postgres is not reachable yet, trying the startup steps again in {Seconds} seconds: {Reason}")]
    private static partial void LogRetry(ILogger logger, double seconds, string reason);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The database startup steps failed and orvano is stopping")]
    private static partial void LogFatal(ILogger logger, Exception exception);
}
