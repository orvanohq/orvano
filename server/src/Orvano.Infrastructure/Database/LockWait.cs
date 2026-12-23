using Npgsql;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// Bounds how long a change waits for a row someone else holds (spec 0101, AC-7): a revoke, a role change or a member
/// removal that meets an approval's running plan waits this long, then answers <c>503</c> <c>service.unavailable</c>
/// with <c>Retry-After</c> (<c>OrvanoExceptionHandler</c>) and changes nothing.
/// </summary>
public static class LockWait
{
    /// <summary>The longest wait for one lock.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private static readonly string Sql = FormattableString.Invariant($"SET LOCAL lock_timeout = {(long)Limit.TotalMilliseconds}");

    /// <summary>Bounds every lock the rest of <paramref name="transaction"/> waits for.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The transaction.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    public static async Task BoundAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
