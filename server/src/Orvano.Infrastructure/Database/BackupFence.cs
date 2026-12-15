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
    public Task<IAsyncDisposable?> TryEnterSharedAsync(CancellationToken cancellationToken) =>
        TryTakeAsync(dataSource, LockName, shared: true, cancellationToken);

    /// <summary>Takes the fence exclusively without waiting; <see langword="null"/> while any delete holds it.</summary>
    public Task<IAsyncDisposable?> TryEnterExclusiveAsync(CancellationToken cancellationToken) =>
        TryTakeAsync(dataSource, LockName, shared: false, cancellationToken);

    /// <summary>
    /// Takes the session advisory lock <paramref name="name"/> on a connection of its own without waiting. The handle
    /// releases it and closes the connection; a lost connection releases it too.
    /// </summary>
    public static async Task<IAsyncDisposable?> TryTakeAsync(NpgsqlDataSource dataSource, string name, bool shared, CancellationToken cancellationToken)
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
                return new Held(connection, name, shared);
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

    private sealed class Held(NpgsqlConnection connection, string name, bool shared) : IAsyncDisposable
    {
        private int _released;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 1)
            {
                return;
            }

            try
            {
                await using var command = new NpgsqlCommand(
                    shared ? "SELECT pg_advisory_unlock_shared(hashtextextended($1, 0))" : "SELECT pg_advisory_unlock(hashtextextended($1, 0))", connection);
                command.Parameters.Add(new NpgsqlParameter { Value = name, NpgsqlDbType = NpgsqlDbType.Text });
                await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException)
            {
                // A broken connection already released its locks; clearing the pool drops it.
                NpgsqlConnection.ClearPool(connection);
            }
            finally
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
