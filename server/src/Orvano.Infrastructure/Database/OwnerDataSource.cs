using Microsoft.Extensions.Logging;
using Npgsql;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// The owner login's small pool. Only the startup steps and the project provisioner may use it (spec 0005, and an
/// architecture test holds the allow list). Statements that carry a password verifier go through a second pool that
/// has no logger, so Npgsql's command log never sees them.
/// </summary>
public sealed class OwnerDataSource : IAsyncDisposable, IDisposable
{
    private readonly NpgsqlDataSource _logged;
    private readonly NpgsqlDataSource _quiet;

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
    }

    /// <summary>The logins this pool belongs to.</summary>
    public DatabaseLogins Logins { get; }

    /// <summary>Opens a connection as the owner login.</summary>
    public ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken) =>
        _logged.OpenConnectionAsync(cancellationToken);

    /// <summary>Drops every pooled owner connection, after the database was dropped and created again (spec 0092, AC-15).</summary>
    internal void ClearPool() => _logged.Clear();

    /// <summary>Opens an owner connection with no logger, for the statements that carry a password verifier.</summary>
    internal ValueTask<NpgsqlConnection> OpenQuietConnectionAsync(CancellationToken cancellationToken) =>
        _quiet.OpenConnectionAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _logged.DisposeAsync().ConfigureAwait(false);
        await _quiet.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _logged.Dispose();
        _quiet.Dispose();
    }
}
