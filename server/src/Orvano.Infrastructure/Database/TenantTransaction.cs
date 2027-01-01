using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Events;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// An open transaction running under one project's role. Every setting it made is local to the transaction, so the
/// pooled connection is clean again after commit or rollback. Dispose it to roll back if it was not committed.
/// </summary>
public sealed class TenantTransaction : IAsyncDisposable
{
    private const string Restore = "SELECT set_config('search_path', $1, true), set_config('role', $2, true)";
    private const string ToPlatform = "SELECT set_config('role', 'none', true), set_config('search_path', 'pg_catalog', true)";

    private readonly string _role;
    private readonly string _searchPath;
    private readonly StatementLimit _limit;
    private readonly IDryRunContext? _dryRun;
    private readonly CommitSignals? _signals;
    private bool _broken;

    internal TenantTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction, string role, string searchPath, StatementLimit limit, IDryRunContext? dryRun = null, CommitSignals? signals = null)
    {
        _dryRun = dryRun;
        _signals = signals;
        Connection = connection;
        Transaction = transaction;
        _role = role;
        _searchPath = searchPath;
        _limit = limit;
    }

    /// <summary>The connection, logged in as the app login and switched to the project's role.</summary>
    public NpgsqlConnection Connection { get; }

    /// <summary>The open transaction. Pass it to every command.</summary>
    public NpgsqlTransaction Transaction { get; }

    /// <summary>
    /// A command in this transaction that may run to the transaction's own statement timeout. Tenant SQL is made here, never
    /// with a plain command, which Npgsql would stop after 30 seconds (<see cref="StatementLimit"/>).
    /// </summary>
    public NpgsqlCommand Command(string sql) => _limit.Command(sql, Connection, Transaction);

    /// <summary>
    /// Commits, or rolls back with no error during a dry run (spec 0006). After a real commit it pulses the scope's
    /// wake signals (spec 0008). Refused after a <see cref="RunAsPlatformAsync"/> callback threw.
    /// </summary>
    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        if (_broken)
        {
            throw new InvalidOperationException("A platform callback failed in this transaction, so it can only be rolled back.");
        }

        if (_dryRun?.Active == true)
        {
            await Transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            _signals?.Clear();
            return;
        }

        await Transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _signals?.Flush();
    }

    /// <summary>Rolls back and drops the scope's wake signal marks.</summary>
    public async Task RollbackAsync(CancellationToken cancellationToken)
    {
        await Transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        _signals?.Clear();
    }

    /// <summary>
    /// Runs the callback as the app login with <c>search_path</c> set to <c>pg_catalog</c>, inside this transaction,
    /// then switches back to the project's role and schema. This is how the outbox and audit writers work in a tenant
    /// transaction without any tenant role holding rights in <c>core</c>. When the callback throws, the transaction
    /// can only be rolled back.
    /// </summary>
    public async Task RunAsPlatformAsync(Func<NpgsqlConnection, NpgsqlTransaction, Task> callback, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (_broken)
        {
            throw new InvalidOperationException("A platform callback failed in this transaction, so it can only be rolled back.");
        }

        _broken = true;
        await using (var toPlatform = new NpgsqlCommand(ToPlatform, Connection, Transaction))
        {
            await toPlatform.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await callback(Connection, Transaction).ConfigureAwait(false);

        await using (var restore = new NpgsqlCommand(Restore, Connection, Transaction))
        {
            restore.Parameters.Add(new NpgsqlParameter { Value = _searchPath, NpgsqlDbType = NpgsqlDbType.Text });
            restore.Parameters.Add(new NpgsqlParameter { Value = _role, NpgsqlDbType = NpgsqlDbType.Text });
            await restore.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        _broken = false;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await Transaction.DisposeAsync().ConfigureAwait(false);
        await Connection.DisposeAsync().ConfigureAwait(false);
    }
}
