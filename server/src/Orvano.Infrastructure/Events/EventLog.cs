using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Events;

/// <summary>One event of the log with its position (spec 0008, "The log reader").</summary>
/// <param name="Position">Its place in the log: rises by 1 with no gaps.</param>
/// <param name="RecordedAt">When the relay moved it into the log.</param>
/// <param name="Event">The envelope as it is delivered.</param>
public sealed record RecordedEvent(long Position, DateTimeOffset RecordedAt, EventEnvelope Event)
{
    /// <summary>The run of the function key that wrote the event (spec 0064, AC-11), or null. It never leaves the server.</summary>
    public Guid? CallRunId { get; init; }

    /// <summary>That key's depth (spec 0064, AC-11), or null. It never leaves the server.</summary>
    public int? CallDepth { get; init; }
}

/// <summary>Reads the ordered event log. Each call uses its own connection.</summary>
public interface IEventLog
{
    /// <summary>
    /// The highest position given out so far, 0 when the log has never held an event. A caller that waits longer than
    /// Npgsql's default of 30 seconds says so with <paramref name="timeout"/>, here and below.
    /// </summary>
    Task<long> GetHeadAsync(CancellationToken cancellationToken, TimeSpan? timeout = null);

    /// <summary>Up to <paramref name="limit"/> events after <paramref name="afterPosition"/>, in position order.</summary>
    Task<IReadOnlyList<RecordedEvent>> ReadAsync(long afterPosition, int limit, CancellationToken cancellationToken);

    /// <summary>The position of an event, or <see langword="null"/> when it is unknown or already trimmed.</summary>
    Task<long?> FindPositionAsync(EventId id, CancellationToken cancellationToken);

    /// <summary>Returns when the relay has moved new events, or when <paramref name="timeout"/> passes.</summary>
    Task WaitForNewAsync(TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// The events in the position window <c>(after, upTo]</c> whose type is one of <paramref name="types"/>, in position
    /// order (spec 0042): a reader that wants a few types never parses the others' payloads.
    /// </summary>
    Task<IReadOnlyList<RecordedEvent>> ReadWindowAsync(long after, long upTo, IReadOnlyCollection<string> types, CancellationToken cancellationToken);

    /// <summary>The lowest position still in the log, or 0 when it is empty: a reader behind it lost events to the trim (spec 0042).</summary>
    Task<long> GetTailAsync(CancellationToken cancellationToken, TimeSpan? timeout = null);

    /// <summary>
    /// Up to <paramref name="limit"/> events of one project in the position window <c>(after, upTo]</c> whose type is one
    /// of <paramref name="types"/>, in position order (spec 0046): a resume reads only its own project's events.
    /// </summary>
    Task<IReadOnlyList<RecordedEvent>> ReadProjectWindowAsync(ProjectId projectId, long after, long upTo, IReadOnlyCollection<string> types, int limit, CancellationToken cancellationToken, TimeSpan? timeout = null);
}

internal sealed class EventLog(NpgsqlDataSource database, IPipelineSignals signals) : IEventLog
{
    public async Task<long> GetHeadAsync(CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await EventRows.HeadAsync(connection, null, cancellationToken, timeout).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RecordedEvent>> ReadAsync(long afterPosition, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await EventRows.ReadAsync(connection, null, afterPosition, afterPosition + limit, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long?> FindPositionAsync(EventId id, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("SELECT position FROM core.events WHERE id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = id.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long position ? position : null;
    }

    public async Task<IReadOnlyList<RecordedEvent>> ReadWindowAsync(long after, long upTo, IReadOnlyCollection<string> types, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(types);
        if (upTo <= after || types.Count == 0)
        {
            return [];
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await EventRows.ReadAsync(connection, null, after, upTo, [.. types], cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RecordedEvent>> ReadProjectWindowAsync(ProjectId projectId, long after, long upTo, IReadOnlyCollection<string> types, int limit, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(types);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        if (upTo <= after || types.Count == 0)
        {
            return [];
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = EventRows.Command(
            $"SELECT {EventRows.Columns} FROM core.events WHERE position > $1 AND position <= $2 AND project_id = $3 AND type = ANY($4) ORDER BY position LIMIT $5",
            connection, null, timeout);
        command.Parameters.Add(new NpgsqlParameter { Value = after, NpgsqlDbType = NpgsqlDbType.Bigint });
        command.Parameters.Add(new NpgsqlParameter { Value = upTo, NpgsqlDbType = NpgsqlDbType.Bigint });
        command.Parameters.Add(new NpgsqlParameter { Value = projectId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = types.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = limit, NpgsqlDbType = NpgsqlDbType.Integer });

        var events = new List<RecordedEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            events.Add(EventRows.Map(reader, 0));
        }

        return events;
    }

    public async Task<long> GetTailAsync(CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = EventRows.Command("SELECT min(position) FROM core.events", connection, null, timeout);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long tail ? tail : 0;
    }

    public Task WaitForNewAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        signals.WaitAsync(PipelineSignal.Events, signals.Generation(PipelineSignal.Events), timeout, cancellationToken);
}

/// <summary>The one row mapping of <c>core.events</c>, shared by the log reader, the consumers and the admin.</summary>
internal static class EventRows
{
    public const string Columns = "position, id, type, resource, organization_id, project_id, actor_type, actor_id, payload::text, occurred_at, recorded_at, call_run_id, call_depth";

    /// <summary>A command that waits as long as <paramref name="timeout"/> says, or Npgsql's default.</summary>
    public static NpgsqlCommand Command(string sql, NpgsqlConnection connection, NpgsqlTransaction? transaction, TimeSpan? timeout)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        if (timeout is { } longest)
        {
            command.CommandTimeout = (int)Math.Ceiling(longest.TotalSeconds);
        }

        return command;
    }

    public static async Task<long> HeadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        await using var command = Command("SELECT last_position FROM core.event_log_state WHERE id", connection, transaction, timeout);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long head ? head : 0;
    }

    /// <summary>The events in <c>(after, upper]</c>, only of <paramref name="types"/> when given, in position order.</summary>
    public static async Task<IReadOnlyList<RecordedEvent>> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long after, long upper, string[]? types, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM core.events WHERE position > $1 AND position <= $2 AND ($3::text[] IS NULL OR type = ANY($3)) ORDER BY position",
            connection,
            transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = after, NpgsqlDbType = NpgsqlDbType.Bigint });
        command.Parameters.Add(new NpgsqlParameter { Value = upper, NpgsqlDbType = NpgsqlDbType.Bigint });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)types ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });

        var events = new List<RecordedEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            events.Add(Map(reader, 0));
        }

        return events;
    }

    /// <summary>Maps the thirteen <see cref="Columns"/> starting at <paramref name="first"/>.</summary>
    public static RecordedEvent Map(NpgsqlDataReader reader, int first)
    {
        using var payload = JsonDocument.Parse(reader.GetString(first + 8));
        var envelope = new EventEnvelope(
            EventId.From(reader.GetGuid(first + 1)),
            reader.GetString(first + 2),
            reader.IsDBNull(first + 3) ? null : reader.GetString(first + 3),
            reader.IsDBNull(first + 4) ? null : OrganizationId.From(reader.GetGuid(first + 4)),
            reader.IsDBNull(first + 5) ? null : ProjectId.From(reader.GetGuid(first + 5)),
            EventActor.From(ActorTypeNames.FromName(reader.GetString(first + 6)), reader.IsDBNull(first + 7) ? null : reader.GetGuid(first + 7)),
            reader.GetFieldValue<DateTimeOffset>(first + 9),
            payload.RootElement.Clone());
        return new RecordedEvent(reader.GetInt64(first), reader.GetFieldValue<DateTimeOffset>(first + 10), envelope)
        {
            CallRunId = reader.IsDBNull(first + 11) ? null : reader.GetGuid(first + 11),
            CallDepth = reader.IsDBNull(first + 12) ? null : reader.GetInt16(first + 12),
        };
    }
}
