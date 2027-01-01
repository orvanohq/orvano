using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Logs.Persistence;

namespace Orvano.Modules.Logs.Partitions;

/// <summary>
/// The day partitions of <c>logs.entries</c> (spec 0065, AC-10), on the owner login, the only login that may change the
/// table. <see cref="EnsureAsync"/> creates yesterday's, today's and the next two days' partitions under an advisory
/// lock; <see cref="DropExpiredAsync"/> finalizes any pending detach, then detaches each partition whose whole UTC day
/// ended more than <c>Logs:Retention</c> ago concurrently on a bare connection and drops it. It touches only relations
/// named <c>entries_YYYYMMDD</c> in the <c>logs</c> schema. There is never a default partition.
/// </summary>
internal sealed partial class LogPartitions(OwnerDataSource owner, IOptions<LogsOptions> options, TimeProvider time, ILogger<LogPartitions> logger)
{
    /// <summary>Days before today that <see cref="EnsureAsync"/> also creates, so a late flush just after midnight finds its day.</summary>
    public const int DaysBack = 1;

    /// <summary>Days after today that <see cref="EnsureAsync"/> creates.</summary>
    public const int DaysAhead = 2;

    private const string LockKey = "orvano.logs.partitions";
    private static readonly StatementLimit DropLimit = new(TimeSpan.FromSeconds(60));
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>The partition name for a UTC day.</summary>
    public static string NameOf(DateOnly day) => "entries_" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    /// <summary>The UTC day a partition name stands for, or null for any other name.</summary>
    public static DateOnly? DayOf(string name) =>
        PartitionName().IsMatch(name) && DateOnly.TryParseExact(name.AsSpan(8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : null;

    /// <summary>The startup step (AC-10): ensure and drop; a failure is logged and does not stop startup.</summary>
    public async Task RunAtStartupAsync(CancellationToken cancellationToken)
    {
        try
        {
            await EnsureAsync(cancellationToken).ConfigureAwait(false);
            await DropExpiredAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            LogStartupFailed(logger, exception.GetType().Name);
        }
    }

    /// <summary>Creates the partitions from yesterday through the day after tomorrow (UTC), if missing.</summary>
    public async Task<int> EnsureAsync(CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var created = 0;
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await owner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction))
            {
                lockCommand.Parameters.Add(LogsSql.Text(LockKey));
                await lockCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var existing = await ListAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            for (var offset = -DaysBack; offset <= DaysAhead; offset++)
            {
                var day = today.AddDays(offset);
                var name = NameOf(day);
                if (existing.Contains(name))
                {
                    continue;
                }

                var from = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var to = day.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                await LogsSql.ExecuteAsync(connection, transaction,
                    $"CREATE TABLE IF NOT EXISTS logs.{name} PARTITION OF logs.entries FOR VALUES FROM ('{from} 00:00:00+00') TO ('{to} 00:00:00+00')",
                    cancellationToken).ConfigureAwait(false);
                await LogsSql.ExecuteAsync(connection, transaction, $"REVOKE ALL ON logs.{name} FROM PUBLIC", cancellationToken).ConfigureAwait(false);
                created++;
                LogCreated(logger, name);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }

        return created;
    }

    /// <summary>Drops every partition whose whole day ended more than <c>Logs:Retention</c> ago. A lock or timeout failure waits for the next run.</summary>
    public async Task<int> DropExpiredAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var dropped = 0;
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await owner.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await LogsSql.ExecuteAsync(connection, null, "SET lock_timeout = '2s'", cancellationToken).ConfigureAwait(false);
            await DropLimit.SetAsync(connection, null, cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (var (name, state) in await ListAllAsync(connection, cancellationToken).ConfigureAwait(false))
                {
                    if (DayOf(name) is not { } day)
                    {
                        continue;
                    }

                    var ended = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                    var expired = ended + options.Value.Retention <= now;
                    try
                    {
                        if (state == RelationState.DetachPending)
                        {
                            await RunLimitedAsync(connection, $"ALTER TABLE logs.entries DETACH PARTITION logs.{name} FINALIZE", cancellationToken).ConfigureAwait(false);
                        }
                        else if (state == RelationState.Attached && expired)
                        {
                            await RunLimitedAsync(connection, $"ALTER TABLE logs.entries DETACH PARTITION logs.{name} CONCURRENTLY", cancellationToken).ConfigureAwait(false);
                        }

                        if (expired)
                        {
                            await RunLimitedAsync(connection, $"DROP TABLE IF EXISTS logs.{name}", cancellationToken).ConfigureAwait(false);
                            dropped++;
                            LogDropped(logger, name);
                        }
                    }
                    catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled
                        or PostgresErrorCodes.ObjectNotInPrerequisiteState)
                    {
                        // The last one: another partition is still pending its detach, and a table may have only one.
                        LogDropDeferred(logger, name, exception.SqlState);
                    }
                }
            }
            finally
            {
                await LogsSql.ExecuteAsync(connection, null, "RESET lock_timeout", CancellationToken.None).ConfigureAwait(false);
                await LogsSql.ExecuteAsync(connection, null, "RESET statement_timeout", CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            Gate.Release();
        }

        return dropped;
    }

    private static async Task RunLimitedAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = DropLimit.Command(sql, connection, null);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<HashSet<string>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        await using var command = new NpgsqlCommand(
            "SELECT c.relname FROM pg_catalog.pg_inherits i JOIN pg_catalog.pg_class c ON c.oid = i.inhrelid WHERE i.inhparent = 'logs.entries'::regclass",
            connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    // Every relation of the schema named like a partition: attached, pending a detach, or detached and left behind. The
    // pending one comes first, since Postgres detaches no other until it is finalized.
    private static async Task<List<(string Name, RelationState State)>> ListAllAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var found = new List<(string, RelationState)>();
        await using var command = new NpgsqlCommand(
            """
            SELECT c.relname,
                   CASE WHEN i.inhrelid IS NULL THEN 0 WHEN i.inhdetachpending THEN 2 ELSE 1 END
            FROM pg_catalog.pg_class c
            LEFT JOIN pg_catalog.pg_inherits i ON i.inhrelid = c.oid AND i.inhparent = 'logs.entries'::regclass
            WHERE c.relnamespace = 'logs'::regnamespace AND c.relkind = 'r' AND c.relname ~ '^entries_[0-9]{8}$'
            ORDER BY coalesce(i.inhdetachpending, false) DESC, c.relname
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            found.Add((reader.GetString(0), (RelationState)reader.GetInt32(1)));
        }

        return found;
    }

    private enum RelationState
    {
        Detached = 0,
        Attached = 1,
        DetachPending = 2,
    }

    [GeneratedRegex(@"^entries_[0-9]{8}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PartitionName();

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the log partition {Name}")]
    private static partial void LogCreated(ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dropped the log partition {Name}")]
    private static partial void LogDropped(ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not drop the log partition {Name} now ({SqlState}); the next run tries again")]
    private static partial void LogDropDeferred(ILogger logger, string name, string sqlState);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The log partition startup step failed ({Error}); the writer and the hourly job try again")]
    private static partial void LogStartupFailed(ILogger logger, string error);
}
