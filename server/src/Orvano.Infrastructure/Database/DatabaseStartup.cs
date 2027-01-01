using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// The database startup steps (spec 0005, "Startup steps"), run in order while holding one advisory lock: ensure the
/// app login, harden the database, check the migration path (spec 0095, AC-7), migrate <c>core</c> then each module,
/// apply grants, ensure the <c>orvano_rls</c> permission functions (spec 0030) and run each module's startup task. The
/// hosted <see cref="DatabaseBootstrapService"/> runs them at every start, and the image's <c>instance migrate</c> once.
/// </summary>
public sealed partial class DatabaseStartup
{
    private readonly OwnerDataSource _owner;
    private readonly AppLoginEnsurer _appLogin;
    private readonly MigrationRunner _migrations;
    private readonly DatabaseSchemaRegistry _registry;
    private readonly IServiceProvider _services;
    private readonly ILogger<DatabaseStartup> _logger;

    internal DatabaseStartup(OwnerDataSource owner, AppLoginEnsurer appLogin, MigrationRunner migrations, DatabaseSchemaRegistry registry,
        IServiceProvider services, ILogger<DatabaseStartup> logger)
    {
        _owner = owner;
        _appLogin = appLogin;
        _migrations = migrations;
        _registry = registry;
        _services = services;
        _logger = logger;
    }

    /// <summary>The advisory lock key: the bytes of <c>ORVANO</c>.</summary>
    public const long LockKey = 87215053033039;

    /// <summary>
    /// Runs every step once and answers the migration path as it was before the migrations. Throws
    /// <see cref="MigrationPathException"/> before any migration when the path is <c>newer_database</c> or
    /// <c>baseline_changed</c>.
    /// </summary>
    public async Task<MigrationPathResult> RunAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _owner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, $"SELECT pg_advisory_lock({LockKey})", cancellationToken).ConfigureAwait(false);

        try
        {
            await _appLogin.EnsureAsync(connection, cancellationToken).ConfigureAwait(false);
            await DatabaseGrants.HardenAsync(connection, _owner.Logins, cancellationToken).ConfigureAwait(false);
            if (!await DatabaseGrants.ReserveFunctionsAsync(connection, _owner.Logins, cancellationToken).ConfigureAwait(false))
            {
                LogConsoleOff(_logger);
            }

            var path = await MigrationPath.ReadAsync(_registry, _services, connection, cancellationToken).ConfigureAwait(false);
            if (!path.CanMigrate)
            {
                throw new MigrationPathException(path);
            }

            await _migrations.RunAsync(connection, cancellationToken).ConfigureAwait(false);
            await DatabaseGrants.ApplyAsync(connection, _owner.Logins, _registry.Registrations, cancellationToken).ConfigureAwait(false);
            await Permissions.RlsRuntime.EnsureAsync(connection, _owner.Logins, cancellationToken).ConfigureAwait(false);
            LogRlsRuntime(_logger);

            foreach (var registration in _registry.Registrations)
            {
                if (registration.StartupTask is { } task)
                {
                    var scope = _services.CreateAsyncScope();
                    await using (scope.ConfigureAwait(false))
                    {
                        await task(scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            return path;
        }
        finally
        {
            await UnlockAsync(connection).ConfigureAwait(false);
        }
    }

    // Also after a failed step: the connection goes back to its pool, where a lock it still held would stop the next try.
    private static async Task UnlockAsync(NpgsqlConnection connection)
    {
        try
        {
            await ExecuteAsync(connection, $"SELECT pg_advisory_unlock({LockKey})", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException)
        {
            // A broken connection already released the lock; clearing the pool drops it.
            NpgsqlConnection.ClearPool(connection);
        }
    }

    /// <summary>Reads the migration path without changing anything or taking the startup lock.</summary>
    public async Task<MigrationPathResult> ReadMigrationPathAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _owner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await MigrationPath.ReadAsync(_registry, _services, connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The migrations this image carries, per registered schema in registration order (for a manifest check).</summary>
    public IReadOnlyList<(string Schema, IReadOnlyCollection<string> Known)> KnownMigrations()
    {
        using var connection = new NpgsqlConnection(_owner.Logins.OwnerConnectionString);
        return [.. _registry.Registrations.Select(r => (r.Schema, MigrationPath.Known(r, _services, connection)))];
    }

    /// <summary>The Postgres server's version and the database's size in bytes, read on the owner login.</summary>
    public async Task<(string ServerVersion, long DatabaseBytes)> DescribeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _owner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("SELECT current_setting('server_version'), pg_database_size(current_database())", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetString(0), reader.GetInt64(1));
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The SQL console is off: the database's owner login is no superuser, so an administrator has to run the one statement on https://orvano.dev/docs/database/sql-console/#a-postgres-of-your-own first")]
    private static partial void LogConsoleOff(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "The permission functions in orvano_rls are in place")]
    private static partial void LogRlsRuntime(ILogger logger);
}
