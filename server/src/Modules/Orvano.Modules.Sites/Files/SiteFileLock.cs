using Npgsql;
using Orvano.Modules.Sites.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Files;

/// <summary>
/// The per site file lock (spec 0076, AC-4 and AC-12): a session advisory lock on a pooled connection of its own, held
/// for a whole upload, a <c>sites.delete_files</c> run or a sweep of the site, so no two of them touch one site's blob
/// folder at once. A hash collision between two sites only serializes them. Disposing the holder unlocks and returns the
/// connection; a broken connection is dropped from the pool, which releases the lock.
/// </summary>
internal sealed class SiteFileLock(NpgsqlDataSource database)
{
    /// <summary>Takes the site's lock without waiting, or answers null when someone holds it.</summary>
    public async Task<Holder?> TryTakeAsync(SiteId siteId, CancellationToken cancellationToken)
    {
        var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = SitesSql.Command("SELECT pg_try_advisory_lock(hashtextextended($1, 0))", connection, null, SitesSql.Text(Key(siteId)));
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
            {
                var holder = new Holder(connection, Key(siteId));
                connection = null;
                return holder;
            }

            return null;
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Takes the site's lock, trying again every half second for up to <paramref name="wait"/>; null when it stays held.</summary>
    public async Task<Holder?> TakeAsync(SiteId siteId, TimeSpan wait, TimeProvider time, CancellationToken cancellationToken)
    {
        var until = time.GetUtcNow() + wait;
        while (true)
        {
            if (await TryTakeAsync(siteId, cancellationToken).ConfigureAwait(false) is { } holder)
            {
                return holder;
            }

            if (time.GetUtcNow() >= until)
            {
                return null;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), time, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string Key(SiteId siteId) => "orvano.sites.files:" + siteId;

    /// <summary>A held lock.</summary>
    internal sealed class Holder(NpgsqlConnection connection, string key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = SitesSql.Command("SELECT pg_advisory_unlock(hashtextextended($1, 0))", connection, null, SitesSql.Text(key));
                await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
            {
                // A broken connection is not pooled again; its session ended, which released the lock.
            }
            finally
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
