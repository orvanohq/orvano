using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Audit;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Audit;

/// <summary>
/// Reads <c>core.audit_events</c> on the app login (spec 0014, "Reading"): in a read only transaction whose statement
/// timeout is <c>Audit:QueryTimeout</c>. The <c>WHERE</c> clause is built from fixed fragments, one per sent filter,
/// with every value as a parameter; no value ever reaches the SQL text. Every predicate on <c>action</c> uses
/// <c>COLLATE "C"</c>, so the action index serves it.
/// </summary>
internal sealed partial class AuditQuery(NpgsqlDataSource database, IOptions<AuditOptions> options, ILogger<AuditQuery> logger)
{
    private const string Columns = """
        SELECT id, occurred_at, actor_type, actor_id, actor_name, action, target_type, target_id,
               organization_id, project_id, diff::text, host(ip), request_id, mcp_tool
        FROM core.audit_events
        """;

    private const string QueryCanceled = "57014";

    /// <summary>
    /// One page, newest first: <c>occurred_at</c> then <c>id</c>, both descending. Fetches <paramref name="limit"/> plus
    /// one rows after the keyset <paramref name="after"/>.
    /// </summary>
    public async Task<List<AuditEvent>> ListAsync(AuditFilters filters, (DateTimeOffset OccurredAt, Guid Id)? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filters);
        var sql = new StringBuilder(Columns);
        var parameters = new List<NpgsqlParameter>();
        var conditions = new List<string>();

        string Next(NpgsqlParameter parameter)
        {
            parameters.Add(parameter);
            return "$" + parameters.Count.ToString(CultureInfo.InvariantCulture);
        }

        if (filters.ProjectId is { } project)
        {
            conditions.Add($"project_id = {Next(Uuid(project.Value))}");
        }

        if (filters.ActorType is { } type)
        {
            conditions.Add($"actor_type = {Next(Text(type.ToName()))}");
        }

        if (filters.Actor is { } actor)
        {
            conditions.Add($"actor_id = {Next(Uuid(actor.Id))} AND actor_type = {Next(Text(actor.Type.ToName()))}");
        }

        if (filters.Action is { } action)
        {
            conditions.Add($"action COLLATE \"C\" = {Next(Text(action))}");
        }

        if (filters.ActionFamily is { } family)
        {
            // The family ends in a dot; '/' is the character after '.', so the range holds exactly the actions that
            // start with the family's whole parts.
            var upper = family[..^1] + "/";
            conditions.Add($"action COLLATE \"C\" >= {Next(Text(family))} AND action COLLATE \"C\" < {Next(Text(upper))}");
        }

        if (filters.TargetType is { } targetType)
        {
            conditions.Add($"target_type = {Next(Text(targetType))}");
        }

        if (filters.TargetId is { } targetId)
        {
            conditions.Add($"target_id = {Next(Text(targetId))}");
        }

        if (filters.OccurredFrom is { } from)
        {
            conditions.Add($"occurred_at >= {Next(Time(from))}");
        }

        if (filters.OccurredUntil is { } until)
        {
            conditions.Add($"occurred_at < {Next(Time(until))}");
        }

        if (filters.ViaMcp is { } viaMcp)
        {
            conditions.Add(viaMcp ? "mcp_tool IS NOT NULL" : "mcp_tool IS NULL");
        }

        if (filters.RequestId is { } request)
        {
            conditions.Add($"request_id = {Next(Uuid(request.Value))}");
        }

        if (after is { } keys)
        {
            conditions.Add($"(occurred_at, id) < ({Next(Time(keys.OccurredAt))}, {Next(Uuid(keys.Id))})");
        }

        if (conditions.Count > 0)
        {
            sql.Append("\nWHERE ").AppendJoin("\n  AND ", conditions);
        }

        sql.Append("\nORDER BY occurred_at DESC, id DESC\nLIMIT ").Append(Next(new NpgsqlParameter { Value = limit + 1, NpgsqlDbType = NpgsqlDbType.Integer }));
        return await ReadAsync(sql.ToString(), parameters, filters.SetNames, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One event, or <see langword="null"/> when no row has this ID.</summary>
    public async Task<AuditEvent?> GetAsync(AuditEventId id, CancellationToken cancellationToken)
    {
        var rows = await ReadAsync(Columns + "\nWHERE id = $1", [Uuid(id.Value)], [], cancellationToken).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    private async Task<List<AuditEvent>> ReadAsync(string sql, List<NpgsqlParameter> parameters, IReadOnlyList<string> filterNames, CancellationToken cancellationToken)
    {
        var timeout = options.Value.QueryTimeout;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using (var setup = new NpgsqlBatch(connection, transaction))
            {
                var setTimeout = new NpgsqlBatchCommand("SELECT set_config('statement_timeout', $1, true)");
                setTimeout.Parameters.Add(Text(((long)timeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture)));
                setup.BatchCommands.Add(new NpgsqlBatchCommand("SET TRANSACTION READ ONLY"));
                setup.BatchCommands.Add(setTimeout);
                await setup.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var events = new List<AuditEvent>();
            await using (var command = new NpgsqlCommand(sql, connection, transaction))
            {
                command.Parameters.AddRange(parameters.ToArray());
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    events.Add(Read(reader));
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return events;
        }
        catch (PostgresException exception) when (exception.SqlState == QueryCanceled)
        {
            // Only the server's own cancel lands here: a client that went away raises OperationCanceledException.
            LogTimedOut(logger, timeout, filterNames.Count == 0 ? "none" : string.Join(", ", filterNames));
            throw new ApiException(AuditErrors.QueryTimeout,
                $"The audit query took longer than {timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds and was stopped.");
        }
    }

    private static AuditEvent Read(NpgsqlDataReader reader)
    {
        var typeName = reader.GetString(2);
        if (!AuditActorTypeNames.TryFromName(typeName, out var type))
        {
            throw new InvalidOperationException($"An audit row has the unknown actor type '{typeName}'.");
        }

        var actorId = reader.IsDBNull(3) || !type.HasId() ? null : FormatActor(type, reader.GetGuid(3));
        return new AuditEvent(
            AuditEventId.From(reader.GetGuid(0)),
            reader.GetFieldValue<DateTimeOffset>(1),
            new AuditActor(type, actorId, reader.IsDBNull(4) || !type.HasId() ? null : reader.GetString(4)),
            reader.GetString(5),
            new AuditTarget(reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7)),
            reader.IsDBNull(8) ? null : OrganizationId.From(reader.GetGuid(8)),
            reader.IsDBNull(9) ? null : ProjectId.From(reader.GetGuid(9)),
            reader.IsDBNull(10) ? null : Diff(reader.GetString(10)),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : RequestId.From(reader.GetGuid(12)),
            reader.IsDBNull(13) ? null : reader.GetString(13));
    }

    private static string FormatActor(AuditActorType type, Guid id) => type switch
    {
        AuditActorType.Account => AccountId.From(id).ToString(),
        AuditActorType.User => UserId.From(id).ToString(),
        AuditActorType.ApiKey => ApiKeyId.From(id).ToString(),
        AuditActorType.Agent => AgentTokenId.From(id).ToString(),
        AuditActorType.Function => FunctionId.From(id).ToString(),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "This actor type has no ID."),
    };

    private static AuditDiffBody Diff(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        return new AuditDiffBody(Side(root, "before"), Side(root, "after"));
    }

    private static JsonElement? Side(JsonElement root, string name) =>
        root.TryGetProperty(name, out var side) && side.ValueKind == JsonValueKind.Object ? side.Clone() : null;

    private static NpgsqlParameter Uuid(Guid value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Uuid };

    private static NpgsqlParameter Text(string value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Text };

    private static NpgsqlParameter Time(DateTimeOffset value) => new() { Value = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };

    [LoggerMessage(Level = LogLevel.Warning, Message = "An audit query hit its {Timeout} statement timeout; filters set: {Filters}")]
    private static partial void LogTimedOut(ILogger logger, TimeSpan timeout, string filters);
}
