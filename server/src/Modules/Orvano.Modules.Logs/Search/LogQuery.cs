using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Modules.Logs.Persistence;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Logs.Search;

/// <summary>A seam for tests only (spec 0065, "Critical test scenarios"): runs inside the search transaction before the query.</summary>
internal interface ILogSearchProbe
{
    Task BeforeQueryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken);
}

/// <summary>What one search reads.</summary>
internal sealed record LogSearch(ProjectId Project, LogFilters Filters, DateTimeOffset Since, DateTimeOffset Until, LogPlace? After, int Limit);

/// <summary>One request's entries: its <c>api</c> entry or null, its function entries, and whether more were left out.</summary>
internal sealed record RequestEntries(LogEntry? Request, IReadOnlyList<LogEntry> Functions, bool FunctionsTruncated);

/// <summary>One stored entry and its place.</summary>
internal sealed record LogRow(LogEntry Entry, long AtMicros, long Seq);

/// <summary>
/// The search SQL of <c>log.list</c> (spec 0065, AC-6, AC-7), built from fixed fragments with every value a parameter:
/// one project under its wall, the range, the filters, the keyset after the cursor, in a read only transaction with
/// <c>statement_timeout</c> <c>Logs:Search:Timeout</c>. A timeout throws <see cref="TimeoutException"/>.
/// </summary>
internal sealed class LogQuery(NpgsqlDataSource database, IOptions<LogsOptions> options, IEnumerable<ILogSearchProbe> probes)
{
    private const string Columns =
        "seq, at, service, level, request_id, message, fields::text, method, route, operation, status, duration_ms, error_code, actor_type, actor_id, function_id, run_id, stream, outcome";

    public async Task<IReadOnlyList<LogRow>> ListAsync(LogSearch search, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(search);
        var sql = new StringBuilder($"SELECT {Columns} FROM logs.entries WHERE project_id = $1 AND at >= $2 AND at <= $3");
        var parameters = new List<NpgsqlParameter>
        {
            LogsSql.Uuid(search.Project.Value),
            LogsSql.Time(search.Since),
            LogsSql.Time(search.Until),
        };

        string Next(NpgsqlParameter parameter)
        {
            parameters.Add(parameter);
            return "$" + parameters.Count.ToString(CultureInfo.InvariantCulture);
        }

        var filters = search.Filters;
        if (filters.Service is { } service)
        {
            sql.Append(" AND service = ").Append(Next(LogsSql.Text(service)));
        }

        if (filters.LevelSet is { } levels)
        {
            sql.Append(" AND level = ANY(").Append(Next(LogsSql.TextArray(levels))).Append(')');
        }

        if (filters.RequestId is { } requestId)
        {
            sql.Append(" AND request_id = ").Append(Next(LogsSql.Uuid(requestId.Value)));
        }

        if (filters.FunctionId is { } functionId)
        {
            sql.Append(" AND function_id = ").Append(Next(LogsSql.Uuid(functionId.Value)));
        }

        if (filters.Query is { } text)
        {
            sql.Append(" AND message ILIKE ").Append(Next(LogsSql.Text(LogFilters.LikePattern(text)))).Append(" ESCAPE '\\'");
        }

        var direction = filters.Ascending ? "ASC" : "DESC";
        if (search.After is { } after)
        {
            var at = Next(LogsSql.Time(LogCursor.FromMicros(after.At)));
            var seq = Next(LogsSql.Bigint(after.Seq));
            sql.Append(filters.Ascending ? " AND (at, seq) > (" : " AND (at, seq) < (").Append(at).Append(", ").Append(seq).Append(')');
        }

        sql.Append(" ORDER BY at ").Append(direction).Append(", seq ").Append(direction).Append(" LIMIT ").Append(Next(LogsSql.Integer(search.Limit + 1)));

        var sqlText = sql.ToString();
        return await RunAsync(search.Project, async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand(sqlText, connection, transaction);
            command.Parameters.AddRange(parameters.ToArray());
            return await ReadAllAsync(command, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The entries of one request (spec 0067, AC-3), by the request ID index: its newest <c>api</c> entry, and its
    /// <c>functions</c> entries oldest first, at most <paramref name="maxFunctions"/>, between <paramref name="since"/>
    /// and <paramref name="until"/>. Same transaction, wall and timeout as a list.
    /// </summary>
    public Task<RequestEntries> ExplainAsync(ProjectId project, RequestId requestId, DateTimeOffset since, DateTimeOffset until, int maxFunctions,
        CancellationToken cancellationToken)
    {
        const string Where = "project_id = $1 AND request_id = $2 AND at >= $3 AND at <= $4";
        return RunAsync(project, async (connection, transaction) =>
        {
            NpgsqlParameter[] Parameters() =>
                [LogsSql.Uuid(project.Value), LogsSql.Uuid(requestId.Value), LogsSql.Time(since), LogsSql.Time(until)];

            await using var api = new NpgsqlCommand(
                $"SELECT {Columns} FROM logs.entries WHERE {Where} AND service = 'api' ORDER BY at DESC, seq DESC LIMIT 1", connection, transaction);
            api.Parameters.AddRange(Parameters());
            var request = (await ReadAllAsync(api, cancellationToken).ConfigureAwait(false)).FirstOrDefault();

            await using var functions = new NpgsqlCommand(
                $"SELECT {Columns} FROM logs.entries WHERE {Where} AND service = 'functions' ORDER BY at ASC, seq ASC LIMIT $5", connection, transaction);
            functions.Parameters.AddRange(Parameters());
            functions.Parameters.Add(LogsSql.Integer(maxFunctions + 1));
            var lines = await ReadAllAsync(functions, cancellationToken).ConfigureAwait(false);
            return new RequestEntries(request?.Entry, [.. lines.Take(maxFunctions).Select(r => r.Entry)], lines.Count > maxFunctions);
        }, cancellationToken);
    }

    private async Task<T> RunAsync<T>(ProjectId project, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> read, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LogsSql.ExecuteAsync(connection, transaction, "SET TRANSACTION READ ONLY", cancellationToken).ConfigureAwait(false);
        var timeout = (int)options.Value.Search.Timeout.TotalMilliseconds;
        await LogsSql.ExecuteAsync(connection, transaction, $"SET LOCAL statement_timeout = {timeout.ToString(CultureInfo.InvariantCulture)}", cancellationToken)
            .ConfigureAwait(false);
        await LogsSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var probe in probes)
            {
                await probe.BeforeQueryAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            }

            return await read(connection, transaction).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            throw new TimeoutException("The log search ran past Logs:Search:Timeout.", exception);
        }
    }

    private static async Task<List<LogRow>> ReadAllAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var rows = new List<LogRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    private static LogRow Read(NpgsqlDataReader reader)
    {
        var seq = reader.GetInt64(0);
        var at = LogsSql.Timestamp(reader, 1);
        var fieldsText = LogsSql.NullableString(reader, 6);
        LogFields? fields = null;
        if (fieldsText is not null)
        {
            using var document = JsonDocument.Parse(fieldsText);
            fields = new LogFields(document.RootElement.Clone());
        }

        var actorType = LogsSql.NullableString(reader, 13);
        var actorId = LogsSql.NullableGuid(reader, 14);
        string? actorText = null;
        if (actorType is not null && actorId is { } id)
        {
            var type = ActorTypeNames.FromName(actorType);
            actorText = type is ActorType.System or ActorType.Anonymous ? null : EventActor.From(type, id).Id;
        }

        var entry = new LogEntry(
            seq.ToString(CultureInfo.InvariantCulture),
            at,
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(5),
            LogsSql.NullableGuid(reader, 4) is { } request ? RequestId.From(request).ToString() : null,
            fields,
            LogsSql.NullableString(reader, 7),
            LogsSql.NullableString(reader, 8),
            LogsSql.NullableString(reader, 9),
            LogsSql.NullableShort(reader, 10),
            LogsSql.NullableInt(reader, 11),
            LogsSql.NullableString(reader, 12),
            actorType,
            actorText,
            LogsSql.NullableGuid(reader, 15) is { } function ? FunctionId.From(function).ToString() : null,
            LogsSql.NullableGuid(reader, 16) is { } run ? RunId.From(run).ToString() : null,
            LogsSql.NullableString(reader, 17),
            LogsSql.NullableString(reader, 18));
        return new LogRow(entry, LogCursor.Micros(at), seq);
    }
}
