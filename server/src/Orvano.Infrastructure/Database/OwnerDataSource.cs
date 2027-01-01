using System.Globalization;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// The owner login's small pool. Only the startup steps and the project provisioner may use it (spec 0005, and an
/// architecture test holds the allow list). Statements that carry a password verifier go through a second pool that
/// has no logger, so Npgsql's command log never sees them. A change that may wait for locks goes through a third, which
/// leaves how long to Postgres.
/// </summary>
public sealed class OwnerDataSource : IAsyncDisposable, IDisposable
{
    private readonly NpgsqlDataSource _logged;
    private readonly NpgsqlDataSource _quiet;
    private readonly NpgsqlDataSource _waiting;

    internal OwnerDataSource(DatabaseLogins logins, int maxPoolSize, ILoggerFactory loggerFactory, Action<NpgsqlConnectionStringBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(logins);
        ArgumentNullException.ThrowIfNull(configure);
        Logins = logins;

        var logged = new NpgsqlDataSourceBuilder(logins.OwnerConnectionString);
        logged.ConnectionStringBuilder.MaxPoolSize = maxPoolSize;
        logged.ConnectionStringBuilder.MinPoolSize = Math.Min(logged.ConnectionStringBuilder.MinPoolSize, maxPoolSize);
        logged.ConnectionStringBuilder.ApplicationName ??= "orvano-owner";
        configure(logged.ConnectionStringBuilder);
        logged.UseLoggerFactory(loggerFactory);
        _logged = logged.Build();

        var quiet = new NpgsqlDataSourceBuilder(logins.OwnerConnectionString);
        quiet.ConnectionStringBuilder.MaxPoolSize = 1;
        quiet.ConnectionStringBuilder.Pooling = false;
        quiet.ConnectionStringBuilder.ApplicationName ??= "orvano-owner";
        configure(quiet.ConnectionStringBuilder);
        _quiet = quiet.Build();

        var waiting = new NpgsqlDataSourceBuilder(logins.OwnerConnectionString);
        waiting.ConnectionStringBuilder.MaxPoolSize = maxPoolSize;
        waiting.ConnectionStringBuilder.MinPoolSize = 0; // Deletes are rare: nothing is kept open for them.
        waiting.ConnectionStringBuilder.ApplicationName ??= "orvano-owner";
        configure(waiting.ConnectionStringBuilder);
        waiting.ConnectionStringBuilder.CommandTimeout = 0;
        waiting.UseLoggerFactory(loggerFactory);
        _waiting = waiting.Build();
    }

    /// <summary>The logins this pool belongs to.</summary>
    public DatabaseLogins Logins { get; }

    /// <summary>Opens a connection as the owner login.</summary>
    public ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken) =>
        _logged.OpenConnectionAsync(cancellationToken);

    /// <summary>
    /// Opens a connection as the owner login for a change that waits up to <paramref name="lockTimeout"/> for each lock.
    /// Postgres ends such a wait, so the connection's commands have no limit of their own: Npgsql's default of 30 seconds
    /// would end a longer wait first, with an exception that says nothing of a lock. One statement may also wait for
    /// several locks in turn, such as a <c>DROP SCHEMA</c> for each table.
    /// </summary>
    public async Task<NpgsqlConnection> OpenConnectionAsync(TimeSpan lockTimeout, CancellationToken cancellationToken)
    {
        var connection = await _waiting.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_catalog.set_config('lock_timeout', $1, false)", connection);
            command.Parameters.Add(new NpgsqlParameter { Value = ((long)lockTimeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture) });
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Drops every pooled owner connection, after the database was dropped and created again (spec 0092, AC-15).</summary>
    internal void ClearPool()
    {
        _logged.Clear();
        _waiting.Clear();
    }

    /// <summary>Opens an owner connection with no logger, for the statements that carry a password verifier.</summary>
    internal ValueTask<NpgsqlConnection> OpenQuietConnectionAsync(CancellationToken cancellationToken) =>
        _quiet.OpenConnectionAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _logged.DisposeAsync().ConfigureAwait(false);
        await _quiet.DisposeAsync().ConfigureAwait(false);
        await _waiting.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _logged.Dispose();
        _quiet.Dispose();
        _waiting.Dispose();
    }
}
