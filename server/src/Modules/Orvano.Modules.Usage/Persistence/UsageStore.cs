using Npgsql;
using Orvano.Modules.Usage.Counting;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Usage.Persistence;

/// <summary>A project's measured row of <c>usage.gauges</c>.</summary>
internal sealed record UsageGauge(
    long UsersTotal,
    long UsersActive24h,
    long UsersActive7d,
    long StorageBytes,
    long StorageFiles,
    int FailingWebhooks,
    int FailingDomains,
    DateTimeOffset MeasuredAt);

/// <summary>A project's hour rows in a range and its measured row, read together.</summary>
internal sealed record UsageRows(IReadOnlyDictionary<DateTimeOffset, UsageCounts> Hours, UsageGauge? Gauge);

/// <summary>
/// Reads <c>usage.hours</c> and <c>usage.gauges</c> (spec 0084, AC-6, AC-7): per project, one short read only transaction
/// on the app login with the wall set, two statements.
/// </summary>
internal sealed class UsageStore(NpgsqlDataSource database)
{
    private const string SelectHours =
        "SELECT hour, requests, errors, function_runs, function_failures FROM usage.hours WHERE project_id = $1 AND hour >= $2 AND hour <= $3";

    private const string SelectGauge =
        """
        SELECT users_total, users_active_24h, users_active_7d, storage_bytes, storage_files, failing_webhooks, failing_domains, measured_at
        FROM usage.gauges WHERE project_id = $1
        """;

    /// <summary>Reads one project's hour rows from <paramref name="since"/> to <paramref name="last"/> (both hour starts) and its measured row.</summary>
    public async Task<UsageRows> ReadAsync(ProjectId projectId, DateTimeOffset since, DateTimeOffset last, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadAsync(connection, projectId, since, last, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads several projects one after another on one connection, in the order given.</summary>
    public async Task<IReadOnlyList<UsageRows>> ReadManyAsync(IReadOnlyList<ProjectId> projectIds, DateTimeOffset since, DateTimeOffset last,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(projectIds);
        var rows = new List<UsageRows>(projectIds.Count);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var projectId in projectIds)
        {
            rows.Add(await ReadAsync(connection, projectId, since, last, cancellationToken).ConfigureAwait(false));
        }

        return rows;
    }

    private static async Task<UsageRows> ReadAsync(NpgsqlConnection connection, ProjectId projectId, DateTimeOffset since, DateTimeOffset last,
        CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await UsageSql.ExecuteAsync(connection, transaction, "SET TRANSACTION READ ONLY", cancellationToken).ConfigureAwait(false);
        await UsageSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);

        var hours = new Dictionary<DateTimeOffset, UsageCounts>();
        await using (var command = new NpgsqlCommand(SelectHours, connection, transaction))
        {
            command.Parameters.Add(UsageSql.Uuid(projectId.Value));
            command.Parameters.Add(UsageSql.Time(since));
            command.Parameters.Add(UsageSql.Time(last));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                hours[UsageSql.Timestamp(reader, 0).ToUniversalTime()] =
                    new UsageCounts(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
            }
        }

        UsageGauge? gauge = null;
        await using (var command = new NpgsqlCommand(SelectGauge, connection, transaction))
        {
            command.Parameters.Add(UsageSql.Uuid(projectId.Value));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                gauge = new UsageGauge(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4),
                    reader.GetInt32(5), reader.GetInt32(6), UsageSql.Timestamp(reader, 7));
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new UsageRows(hours, gauge);
    }
}
