using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// <see cref="IBackupFence"/> (spec 0092, AC-5): the session advisory lock <c>orvano.backups.files</c>, held on a
/// connection of its own for as long as the handle lives. Deletes take it shared; a backup takes it exclusively.
/// </summary>
public sealed class BackupFence(NpgsqlDataSource dataSource) : IBackupFence
{
    /// <summary>The lock's name, hashed into its key with <c>hashtextextended</c>.</summary>
    public const string LockName = "orvano.backups.files";

    /// <inheritdoc />
    public async Task<IAsyncDisposable?> TryEnterSharedAsync(CancellationToken cancellationToken) =>
        await TryTakeAsync(dataSource, LockName, shared: true, cancellationToken).ConfigureAwait(false);

    /// <summary>Takes the fence exclusively without waiting; <see langword="null"/> while any delete holds it.</summary>
    public Task<HeldLock?> TryEnterExclusiveAsync(CancellationToken cancellationToken) =>
        TryTakeAsync(dataSource, LockName, shared: false, cancellationToken);

    /// <summary>
    /// Takes the session advisory lock <paramref name="name"/> on a connection of its own without waiting. The handle
    /// releases it and closes the connection; a lost connection releases it too.
    /// </summary>
    public static async Task<HeldLock?> TryTakeAsync(NpgsqlDataSource dataSource, string name, bool shared, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = new NpgsqlCommand(
                shared ? "SELECT pg_try_advisory_lock_shared(hashtextextended($1, 0))" : "SELECT pg_try_advisory_lock(hashtextextended($1, 0))", connection);
            command.Parameters.Add(new NpgsqlParameter { Value = name, NpgsqlDbType = NpgsqlDbType.Text });
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
            {
                return new HeldLock(connection, name, shared);
            }
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        await connection.DisposeAsync().ConfigureAwait(false);
        return null;
    }
}

/// <summary>A session advisory lock and the connection it lives on. Disposing it releases both.</summary>
public sealed class HeldLock : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;
    private readonly string _name;
    private readonly bool _shared;
    private int _released;

    internal HeldLock(NpgsqlConnection connection, string name, bool shared)
    {
        _connection = connection;
        _name = name;
        _shared = shared;
    }

    /// <summary>
    /// Whether the lock was held all the time until now: it lives as long as its connection, which never connects again on
    /// its own, so one answer on it proves it.
    /// </summary>
    public async Task<bool> IsHeldAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var command = new NpgsqlCommand("SELECT 1", _connection);
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) == 1)
        {
            return;
        }

        try
        {
            await using var command = new NpgsqlCommand(
                _shared ? "SELECT pg_advisory_unlock_shared(hashtextextended($1, 0))" : "SELECT pg_advisory_unlock(hashtextextended($1, 0))", _connection);
            command.Parameters.Add(new NpgsqlParameter { Value = _name, NpgsqlDbType = NpgsqlDbType.Text });
            await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException)
        {
            // A broken connection already released its locks; clearing the pool drops it.
            NpgsqlConnection.ClearPool(_connection);
        }
        finally
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
