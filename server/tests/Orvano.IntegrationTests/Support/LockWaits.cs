using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Waits until another session's statement waits for a row lock a test holds, so a race runs in a known order.</summary>
internal static class LockWaits
{
    /// <summary>
    /// Returns once a statement holding <paramref name="query"/> waits for a lock in the database of
    /// <paramref name="superuser"/>: only a superuser sees the wait events of another login's sessions.
    /// </summary>
    public static async Task UntilBlockedAsync(string superuser, string query, Task waiting, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 400; i++)
        {
            if (await ScalarAsync<long>(superuser, """
                SELECT count(*) FROM pg_stat_activity
                WHERE wait_event_type = 'Lock' AND datname = current_database() AND position($1 in query) > 0 AND pid <> pg_backend_pid()
                """, cancellationToken, query) > 0)
            {
                return;
            }

            if (waiting.IsCompleted)
            {
                await waiting;
                throw new InvalidOperationException($"The work ended and never waited for a lock in: {query}");
            }

            await Task.Delay(25, cancellationToken);
        }

        throw new TimeoutException($"Nothing waited for a lock in: {query}");
    }
}
