using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Sql;

/// <summary>What a console run ended in (spec 0039, AC-18 and AC-19).</summary>
internal enum SqlOutcome
{
    Ok,
    NotAQuery,
    ReadOnly,
    Timeout,
    Failed,
    Cancelled,
    Busy,
    Unavailable,
}

/// <summary>One console run's end: the result, or the problem to answer, with what the audit row and log record.</summary>
internal sealed record SqlRun(SqlOutcome Outcome, DbSqlResult? Result, ProblemResult? Problem, string? SqlState, int RowCount, long DurationMs)
{
    /// <summary>The outcome's wire name, as the audit row and the meter carry it.</summary>
    public string OutcomeName => Outcome switch
    {
        SqlOutcome.Ok => "ok",
        SqlOutcome.NotAQuery => "not_a_query",
        SqlOutcome.ReadOnly => "read_only",
        SqlOutcome.Timeout => "timeout",
        SqlOutcome.Failed => "failed",
        SqlOutcome.Cancelled => "cancelled",
        SqlOutcome.Busy => "busy",
        _ => "unavailable",
    };

    /// <summary>Whether the run gets an audit row: everything but a busy or unavailable answer (AC-18). A dry run never does.</summary>
    public bool Audited => Outcome is not (SqlOutcome.Busy or SqlOutcome.Unavailable);
}

/// <summary>
/// Runs one console query (spec 0039, "Flows", Run): the text checks, a slot, a fresh connection as the project's SQL
/// login, a read only transaction with the statement timeout, the caller's text inside <c>DECLARE ... CURSOR FOR</c>,
/// a describe of the <c>FETCH</c> for the columns, then the <c>FETCH</c> itself read as text under the caps. The
/// connection is closed after every run.
/// </summary>
internal sealed partial class SqlRunner(
    ProjectSqlLogin login,
    SqlGate gate,
    DatabaseMetrics metrics,
    IOptions<DatabaseModuleOptions> options,
    ILogger<SqlRunner> logger)
{
    /// <summary>The longest <c>sql</c> a request may send, in UTF-16 code units.</summary>
    public const int MaxSqlLength = 100_000;

    /// <summary>The highest <c>max_rows</c>.</summary>
    public const int MaxRowsLimit = 1_000;

    /// <summary>The <c>max_rows</c> when the body leaves it out.</summary>
    public const int DefaultMaxRows = 500;

    /// <summary>Values are cut to this many Unicode code points (AC-8).</summary>
    public const int MaxValueChars = 10_000;

    /// <summary>The text the caller's query is wrapped in; it is sent exactly once, with nothing after it.</summary>
    public const string CursorPrefix = "DECLARE orvano_sql NO SCROLL CURSOR FOR ";

    /// <summary>How long after the statement timeout the backstop fires (AC-11).</summary>
    public static readonly TimeSpan Backstop = TimeSpan.FromSeconds(5);

    private const string Begin = "BEGIN TRANSACTION ISOLATION LEVEL READ COMMITTED, READ ONLY";
    private const string SetTimeout = "SELECT pg_catalog.set_config('statement_timeout', $1, true)";
    private const string TypeNames = """
        SELECT pg_catalog.format_type(t.type_oid, NULL)
        FROM pg_catalog.unnest($1::pg_catalog.oid[]) WITH ORDINALITY AS t(type_oid, n)
        ORDER BY t.n
        """;

    private const string IdleInTransactionTimeout = "25P03";

    /// <summary>
    /// Runs <paramref name="sql"/> in <paramref name="database"/> of <paramref name="project"/>, on that database's own
    /// SQL login (spec 0094, AC-17). <paramref name="checkText"/> is off only in tests that
    /// prove the walls hold without the text checks (AC-10); the text is then sent as it came.
    /// </summary>
    public async Task<SqlRun> RunAsync(ProjectId project, DatabaseId database, string sql, int maxRows, bool dryRun, CancellationToken aborted, bool checkText = true)
    {
        ArgumentNullException.ThrowIfNull(sql);
        string text;
        if (checkText)
        {
            var (checkedText, refusal) = SqlQueryText.Check(sql);
            if (checkedText is null)
            {
                return Finish(project, dryRun, new SqlRun(SqlOutcome.NotAQuery, null, DatabaseErrors.SqlNotAQuery.Problem(refusal!), null, 0, 0));
            }

            text = checkedText;
        }
        else
        {
            text = sql;
        }

        using var slot = gate.TryEnter(project);
        if (slot is null)
        {
            return Finish(project, dryRun, Busy("Too many console queries are running; this one did not start."));
        }

        var timeout = options.Value.Sql.StatementTimeout;
        using var backstop = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        backstop.CancelAfter(timeout + Backstop);
        var token = backstop.Token;
        var ran = 0L;

        ProjectSqlConnection? opened = null;
        try
        {
            try
            {
                opened = await login.OpenAsync(project, database, timeout + Backstop, token).ConfigureAwait(false);
            }
            catch (ProjectSqlLoginUnavailableException exception)
            {
                return Finish(project, dryRun, Unavailable(exception.Message));
            }

            var connection = opened.Connection;
            await using (var start = new NpgsqlBatch(connection))
            {
                start.BatchCommands.Add(new NpgsqlBatchCommand(Begin));
                var set = new NpgsqlBatchCommand(SetTimeout);
                set.Parameters.Add(new NpgsqlParameter
                {
                    Value = ((long)timeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
                    NpgsqlDbType = NpgsqlDbType.Text,
                });
                start.BatchCommands.Add(set);
                await start.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            await using (var declare = new NpgsqlCommand(CursorPrefix + text, connection))
            {
                await declare.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            var fetchText = string.Create(CultureInfo.InvariantCulture, $"FETCH FORWARD {maxRows + 1} FROM orvano_sql");
            var columns = await DescribeAsync(connection, fetchText, token).ConfigureAwait(false);

            DbSqlResult result;
            if (dryRun)
            {
                result = new DbSqlResult(columns, [], 0, false, false, 0);
            }
            else
            {
                var started = Stopwatch.GetTimestamp();
                result = await FetchAsync(connection, fetchText, columns, maxRows, token).ConfigureAwait(false);
                ran = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                result = result with { DurationMs = ran };
            }

            await RollbackAsync(connection).ConfigureAwait(false);
            return Finish(project, dryRun, new SqlRun(SqlOutcome.Ok, result, null, null, result.RowCount, result.DurationMs));
        }
        catch (Exception exception) when (exception is NpgsqlException or OperationCanceledException or TimeoutException)
        {
            return Finish(project, dryRun, Map(exception, aborted.IsCancellationRequested));
        }
        finally
        {
            if (opened is not null)
            {
                await opened.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>The detail of a Postgres refusal: <c>"&lt;SQLSTATE&gt;: &lt;message&gt;"</c> and the position in the caller's text (AC-12).</summary>
    public static string Detail(string sqlState, string message, int position)
    {
        var detail = $"{sqlState}: {message}";
        var inText = position - CursorPrefix.Length;
        return position > 0 && inText > 0 ? string.Create(CultureInfo.InvariantCulture, $"{detail} (at character {inText})") : detail;
    }

    /// <summary>
    /// Cuts <paramref name="buffer"/> to <paramref name="maxCodePoints"/> code points without splitting a surrogate pair.
    /// Answers the length kept, in characters.
    /// </summary>
    public static int CodePointCut(ReadOnlySpan<char> buffer, int maxCodePoints)
    {
        var i = 0;
        var count = 0;
        while (i < buffer.Length && count < maxCodePoints)
        {
            i += char.IsHighSurrogate(buffer[i]) && i + 1 < buffer.Length && char.IsLowSurrogate(buffer[i + 1]) ? 2 : 1;
            count++;
        }

        return i;
    }

    // The FETCH's row description without running it (Npgsql sends Parse and Describe only), then the type names for
    // its OIDs. Both run before the caller's query can change any setting.
    private static async Task<List<DbSqlColumn>> DescribeAsync(NpgsqlConnection connection, string fetchText, CancellationToken token)
    {
        var names = new List<string>();
        var oids = new List<uint>();
        await using (var describe = new NpgsqlCommand(fetchText, connection) { AllResultTypesAreUnknown = true })
        await using (var reader = await describe.ExecuteReaderAsync(CommandBehavior.SchemaOnly, token).ConfigureAwait(false))
        {
            for (var i = 0; i < reader.FieldCount; i++)
            {
                names.Add(reader.GetName(i));
                oids.Add(reader.GetDataTypeOID(i));
            }
        }

        if (names.Count == 0)
        {
            return [];
        }

        var types = new List<string>(names.Count);
        await using (var command = new NpgsqlCommand(TypeNames, connection))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = oids.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Oid });
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                types.Add(reader.IsDBNull(0) ? "unknown" : reader.GetString(0));
            }
        }

        return [.. names.Select((name, i) => new DbSqlColumn(name, i < types.Count ? types[i] : "unknown"))];
    }

    // The FETCH, every value as text (AllResultTypesAreUnknown), read as a stream: each value keeps its first
    // MaxValueChars code points, and the read stops at max_rows or before the row that would pass the size cap.
    private async Task<DbSqlResult> FetchAsync(NpgsqlConnection connection, string fetchText, IReadOnlyList<DbSqlColumn> columns, int maxRows, CancellationToken token)
    {
        var maxBytes = options.Value.Sql.MaxResultBytes;
        var rows = new List<IReadOnlyList<string?>>();
        var buffer = new char[(MaxValueChars * 2) + 1];
        long bytes = 0;
        var truncated = false;
        var valuesTruncated = false;

        await using var fetch = new NpgsqlCommand(fetchText, connection) { AllResultTypesAreUnknown = true };
        await using var reader = await fetch.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token).ConfigureAwait(false);
        var fields = reader.FieldCount;
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            if (rows.Count == maxRows)
            {
                truncated = true;
                break;
            }

            var row = new string?[fields];
            long rowBytes = 0;
            var rowCut = false;
            for (var i = 0; i < fields; i++)
            {
                if (await reader.IsDBNullAsync(i, token).ConfigureAwait(false))
                {
                    continue;
                }

                var (value, cut) = await ReadValueAsync(reader, i, buffer, token).ConfigureAwait(false);
                row[i] = value;
                rowBytes += Encoding.UTF8.GetByteCount(value);
                rowCut |= cut;
            }

            if (bytes + rowBytes > maxBytes)
            {
                truncated = true;
                break;
            }

            bytes += rowBytes;
            valuesTruncated |= rowCut;
            rows.Add(row);
        }

        return new DbSqlResult(columns, rows, rows.Count, truncated, valuesTruncated, 0);
    }

    private static async Task<(string Value, bool Cut)> ReadValueAsync(NpgsqlDataReader reader, int ordinal, char[] buffer, CancellationToken token)
    {
        using var text = await reader.GetTextReaderAsync(ordinal, token).ConfigureAwait(false);
        var filled = 0;
        while (filled < buffer.Length)
        {
            var read = await text.ReadAsync(buffer.AsMemory(filled), token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            filled += read;
        }

        var kept = CodePointCut(buffer.AsSpan(0, filled), MaxValueChars);
        return (new string(buffer, 0, kept), kept < filled);
    }

    // Ends the transaction when the connection can still take a statement; closing the connection ends it otherwise.
    private static async Task RollbackAsync(NpgsqlConnection connection)
    {
        if (connection.FullState != ConnectionState.Open)
        {
            return;
        }

        try
        {
            await using var rollback = new NpgsqlCommand("ROLLBACK", connection);
            await rollback.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (NpgsqlException)
        {
            // The connection is closed next, which ends the transaction anyway.
        }
    }

    // The error map of spec 0039 ("Flows"), first match wins.
    private static SqlRun Map(Exception exception, bool abortedByCaller)
    {
        if (abortedByCaller)
        {
            return new SqlRun(SqlOutcome.Cancelled, null, null, null, 0, 0);
        }

        var postgres = exception as PostgresException ?? exception.InnerException as PostgresException;
        var state = postgres?.SqlState;
        if (state is PostgresErrorCodes.QueryCanceled or PostgresErrorCodes.LockNotAvailable or IdleInTransactionTimeout
            || (postgres is null && (exception is OperationCanceledException or TimeoutException || exception.InnerException is TimeoutException)))
        {
            var code = state ?? PostgresErrorCodes.QueryCanceled;
            var message = postgres?.MessageText ?? "The query ran past the time limit and was stopped.";
            return Refused(SqlOutcome.Timeout, DatabaseErrors.SqlTimeout, code, message, postgres?.Position ?? 0, postgres?.Hint);
        }

        if (state == PostgresErrorCodes.ReadOnlySqlTransaction)
        {
            return Refused(SqlOutcome.ReadOnly, DatabaseErrors.SqlReadOnly, state, postgres!.MessageText, postgres.Position, postgres.Hint);
        }

        if (state == PostgresErrorCodes.TooManyConnections)
        {
            return Busy("The project's SQL login has no free connection.");
        }

        if (postgres is null
            || state is PostgresErrorCodes.InvalidPassword or PostgresErrorCodes.InvalidAuthorizationSpecification
                or PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.CrashShutdown or PostgresErrorCodes.CannotConnectNow
            || state!.StartsWith("08", StringComparison.Ordinal))
        {
            return Unavailable(state is null ? "The connection to Postgres failed." : $"Postgres refused the connection ({state}).");
        }

        return Refused(SqlOutcome.Failed, DatabaseErrors.SqlFailed, state, postgres.MessageText, postgres.Position, postgres.Hint);
    }

    private static SqlRun Refused(SqlOutcome outcome, ErrorDefinition definition, string state, string message, int position, string? hint) =>
        new(outcome, null, definition.Problem(Detail(state, message, position), string.IsNullOrWhiteSpace(hint) ? null : hint,
            [new FieldError("body", "sql", state, message)]), state, 0, 0);

    private static SqlRun Busy(string detail) =>
        new(SqlOutcome.Busy, null, DatabaseErrors.SqlBusy.Problem(detail).WithHeader("Retry-After", "1"), null, 0, 0);

    private static SqlRun Unavailable(string detail) =>
        new(SqlOutcome.Unavailable, null, DatabaseErrors.SqlUnavailable.Problem(detail), null, 0, 0);

    private SqlRun Finish(ProjectId project, bool dryRun, SqlRun run)
    {
        if (!dryRun)
        {
            metrics.SqlRan(run.OutcomeName, run.DurationMs);
            LogRan(logger, project, run.OutcomeName, run.SqlState ?? "-", run.RowCount, run.DurationMs);
        }

        return run;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Ran a SQL console query in {ProjectId}: {Outcome}, SQLSTATE {SqlState}, {RowCount} rows in {DurationMs} ms")]
    private static partial void LogRan(ILogger logger, ProjectId projectId, string outcome, string sqlState, int rowCount, long durationMs);
}
