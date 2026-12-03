using Npgsql;
using NpgsqlTypes;

namespace Orvano.IntegrationTests;

/// <summary>
/// The audit coverage check (spec 0014, AC-10): every event a host saw appear in <c>core.outbox_events</c> or
/// <c>core.events</c> while it ran has an audit row with the same action and time. <see cref="OrvanoAppFactory"/> takes
/// a snapshot of the events already there once the database is ready and runs <see cref="FindMissingAsync"/> when it is
/// disposed, so one test's leftovers never fail another test sharing the database.
/// </summary>
public static class AuditCoverage
{
    /// <summary>
    /// Test only event types that do not start with <c>probe.</c> and never get an audit row. A test that plants another
    /// one adds it here.
    /// </summary>
    public static IReadOnlyList<string> ProbeTypes { get; } = ["x.y", "x.y.z", "note.added"];

    private const string Snapshot = """
        SELECT id FROM core.outbox_events
        UNION ALL
        SELECT id FROM core.events
        """;

    private const string Missing = """
        SELECT DISTINCT e.type FROM (
          SELECT id, type, occurred_at FROM core.outbox_events
          UNION ALL
          SELECT id, type, occurred_at FROM core.events
        ) e
        WHERE NOT (e.id = ANY($1))
          AND e.type NOT LIKE 'probe.%'
          AND NOT (e.type = ANY($2))
          AND NOT EXISTS (
            SELECT 1 FROM core.audit_events a
            WHERE a.action = e.type AND a.occurred_at = e.occurred_at)
        ORDER BY 1
        """;

    /// <summary>Turns the check off for this host: a test that writes an event with no audit row on purpose says why.</summary>
    public static void Skip(OrvanoAppFactory factory, string reason)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        factory.AuditCoverageSkipped = reason;
    }

    // Short timeouts, so a test that stopped its database never waits long on the check.
    private static string Bounded(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { Timeout = 5, CommandTimeout = 15, Pooling = false }.ConnectionString;

    /// <summary>The IDs of every event already in the outbox or the log.</summary>
    internal static async Task<Guid[]> SnapshotAsync(string ownerConnectionString, CancellationToken cancellationToken)
    {
        await using var database = NpgsqlDataSource.Create(Bounded(ownerConnectionString));
        await using var command = database.CreateCommand(Snapshot);
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetGuid(0));
        }

        return [.. ids];
    }

    /// <summary>The event types written since the snapshot that have no audit row with the same action and time.</summary>
    internal static async Task<List<string>> FindMissingAsync(string ownerConnectionString, Guid[] snapshot, CancellationToken cancellationToken)
    {
        await using var database = NpgsqlDataSource.Create(Bounded(ownerConnectionString));
        await using var command = database.CreateCommand(Missing);
        command.Parameters.Add(new NpgsqlParameter { Value = snapshot, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = ProbeTypes.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        var types = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            types.Add(reader.GetString(0));
        }

        return types;
    }
}
