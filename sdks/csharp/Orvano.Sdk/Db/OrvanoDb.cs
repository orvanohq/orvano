using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Orvano.Sdk;

/// <summary>
/// <c>orvano.Db</c> (spec 0073, AC-9): chained queries on the tables of the project's <c>default</c> database, by name
/// on <see cref="JsonObject"/> rows or typed through a generated <c>OrvanoTypes.cs</c>; <see cref="Database"/> picks
/// another database of the project (spec 0094).
/// </summary>
public sealed partial class OrvanoDb
{
    private readonly RowService _row;
    private readonly string _database;

    internal OrvanoDb(RowService row, string database = "default")
    {
        _row = row;
        _database = database;
    }

    /// <summary>The database these queries act on: <c>default</c> for <c>orvano.Db</c>.</summary>
    public string Name => _database;

    /// <summary>
    /// The database called <paramref name="name"/> (such as <c>analytics</c>) of the project.
    /// <c>Database("default")</c> is the same as <c>orvano.Db</c>.
    /// </summary>
    /// <param name="name">The database's name: 1 to 32 lowercase letters, digits and underscores, starting with a letter.</param>
    public OrvanoDb Database(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!DatabaseName().IsMatch(name))
        {
            throw new ArgumentException("Not a database name: use 1 to 32 lowercase letters, digits and underscores, starting with a letter.", nameof(name));
        }

        return new OrvanoDb(_row, name);
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{0,31}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DatabaseName();

    /// <summary>A query on <paramref name="table"/> by name, answering <see cref="JsonObject"/> rows.</summary>
    /// <param name="table">The table's name.</param>
    public RowQuery From(string table)
    {
        ArgumentException.ThrowIfNullOrEmpty(table);
        return new RowQuery(_row, new QueryState(_database, table));
    }

    /// <summary>A typed query on <paramref name="table"/>, such as <c>Tables.Posts</c>.</summary>
    /// <typeparam name="TRow">The row it answers.</typeparam>
    /// <typeparam name="TInsert">The values that create a row.</typeparam>
    /// <typeparam name="TUpdate">The values that change a row.</typeparam>
    /// <param name="table">The table from <c>OrvanoTypes.cs</c>.</param>
    public TableQuery<TRow, TInsert, TUpdate> Table<TRow, TInsert, TUpdate>(OrvanoTable<TRow, TInsert, TUpdate> table)
        where TInsert : RowInsert
        where TUpdate : RowUpdate
    {
        ArgumentNullException.ThrowIfNull(table);
        return new TableQuery<TRow, TInsert, TUpdate>(_row, table, new QueryState(_database, table.Name));
    }
}

/// <summary>What a query holds; every builder step copies it.</summary>
internal sealed record QueryState(string Database, string Table)
{
    public IReadOnlyList<string> Filters { get; init; } = [];

    public IReadOnlyList<string> Sorts { get; init; } = [];

    public string? Select { get; init; }

    public IReadOnlyList<string> Expansions { get; init; } = [];

    public int? Limit { get; init; }

    public string? Cursor { get; init; }

    public string? Filter => Filters.Count == 0 ? null : string.Join(',', Filters);

    public string? Sort => Sorts.Count == 0 ? null : string.Join(',', Sorts);

    /// <summary>The select a typed query sends: none, or <c>*</c> plus each expansion.</summary>
    public string? SentSelect => Expansions.Count == 0 ? Select : string.Join(',', ["*", .. Expansions]);

    public QueryState WithFilter(string condition) => this with { Filters = [.. Filters, condition] };

    public QueryState WithOrder(string column, bool descending) => this with { Sorts = [.. Sorts, (descending ? "-" : "") + column] };

    public void RefuseQuery(string write)
    {
        if (Filters.Count > 0 || Sorts.Count > 0 || Limit is not null || Cursor is not null)
        {
            throw new InvalidOperationException(
                $"{write} targets one row by ID, so it cannot run on a query holding filters, an order, a limit or a cursor. Start from orvano.Db.");
        }
    }

    /// <summary>A create is hidden when it answered exactly <c>{id}</c> but the select asked for more.</summary>
    public bool Hidden(JsonObject row) => SentSelect != "id" && row.Count == 1 && row.ContainsKey("id");
}

/// <summary>The calls both builders end in, on the generated <c>row</c> service.</summary>
internal sealed class QueryRunner(RowService row, QueryState state)
{
    public Task<Page<JsonObject>> PageAsync(CancellationToken cancellationToken) => ListAsync(state.Cursor, cancellationToken);

    public IAsyncEnumerable<JsonObject> ListAllAsync(CancellationToken cancellationToken) =>
        Pages.WalkAsync(ListAsync, state.Cursor, cancellationToken);

    public async Task<long> CountAsync(CancellationToken cancellationToken) =>
        (await row.CountAsync(state.Database, state.Table, filter: state.Filter, cancellationToken: cancellationToken).ConfigureAwait(false)).Count;

    public async Task<JsonObject?> FindAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        try
        {
            return await row.GetAsync(state.Database, state.Table, id, select: state.SentSelect, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OrvanoApiException error) when (error.Code == "db.row_not_found")
        {
            return null;
        }
    }

    public async Task<JsonObject> InsertAsync(JsonObject values, string? idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        state.RefuseQuery("InsertAsync");
        var created = await row.CreateAsync(state.Database, state.Table, values, select: state.SentSelect, idempotencyKey: idempotencyKey, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return state.Hidden(created) ? throw new OrvanoRowHiddenException([IdOf(created)], [created]) : created;
    }

    public async Task<IReadOnlyList<JsonObject>> InsertManyAsync(IEnumerable<JsonObject> values, string? idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        state.RefuseQuery("InsertManyAsync");
        var answer = await row.CreateManyAsync(
                state.Database, state.Table, new DbRowBulkInsert { Rows = [.. values] }, select: state.SentSelect, idempotencyKey: idempotencyKey, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return answer.Data.Any(state.Hidden) ? throw new OrvanoRowHiddenException([.. answer.Data.Select(IdOf)], answer.Data) : answer.Data;
    }

    public async Task<string> InsertIdAsync(JsonObject values, string? idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        state.RefuseQuery("InsertIdAsync");
        var created = await row.CreateAsync(state.Database, state.Table, values, select: "id", idempotencyKey: idempotencyKey, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return IdOf(created);
    }

    public Task<JsonObject> UpdateAsync(string id, JsonObject values, string? idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(values);
        state.RefuseQuery("UpdateAsync");
        return row.UpdateAsync(state.Database, state.Table, id, values, select: state.SentSelect, idempotencyKey: idempotencyKey, cancellationToken: cancellationToken);
    }

    public Task DeleteAsync(string id, string? idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        state.RefuseQuery("DeleteAsync");
        return row.DeleteAsync(state.Database, state.Table, id, idempotencyKey: idempotencyKey, cancellationToken: cancellationToken);
    }

    private Task<Page<JsonObject>> ListAsync(string? cursor, CancellationToken cancellationToken) =>
        row.ListAsync(state.Database, state.Table, filter: state.Filter, sort: state.Sort, select: state.SentSelect, limit: state.Limit, cursor: cursor, cancellationToken: cancellationToken);

    private static string IdOf(JsonObject created) =>
        RowJson.TextOf(created["id"]) ?? created["id"]?.ToJsonString() ?? throw new OrvanoResponseException(200, null, new JsonException("A created row has no id."));
}

/// <summary>
/// A query on one table by name, on <see cref="JsonObject"/> rows (spec 0073, AC-9): <c>orvano.Db.From("posts").Eq("published", true)</c>.
/// Every method answers a new query. Writes target one ID and throw <see cref="InvalidOperationException"/> on a query
/// holding filters, an order, a limit or a cursor. A create the caller may not read throws <see cref="OrvanoRowHiddenException"/>.
/// </summary>
public sealed partial class RowQuery
{
    private readonly RowService _row;
    private readonly QueryState _state;

    internal RowQuery(RowService row, QueryState state)
    {
        _row = row;
        _state = state;
    }

    private QueryRunner Run => new(_row, _state);

    private RowQuery With(QueryState state) => new(_row, state);

    private RowQuery Condition(string column, string op, string encoded)
    {
        ArgumentException.ThrowIfNullOrEmpty(column);
        return With(_state.WithFilter($"{column}.{op}.{encoded}"));
    }

    /// <summary>The fields to answer: column names, <c>*</c>, and related rows as <c>column(fields)</c> or <c>key:column(fields)</c>. Whitespace is dropped.</summary>
    /// <param name="fields">The select.</param>
    public RowQuery Select(string fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        return With(_state with { Select = Whitespace().Replace(fields, "") });
    }

    /// <summary>Rows whose <paramref name="column"/> equals <paramref name="value"/> (a string, long, int, bool, <see cref="DateTimeOffset"/> or enum value).</summary>
    /// <param name="column">The column.</param>
    /// <param name="value">The value.</param>
    public RowQuery Eq(string column, object value) => Condition(column, "eq", FilterEncoding.Encode(value));

    /// <summary>Rows whose <paramref name="column"/> differs from <paramref name="value"/>.</summary>
    /// <inheritdoc cref="Eq(string, object)" />
    public RowQuery Neq(string column, object value) => Condition(column, "neq", FilterEncoding.Encode(value));

    /// <summary>Rows whose <paramref name="column"/> is greater than <paramref name="value"/>.</summary>
    /// <inheritdoc cref="Eq(string, object)" />
    public RowQuery Gt(string column, object value) => Condition(column, "gt", FilterEncoding.Encode(value));

    /// <summary>Rows whose <paramref name="column"/> is greater than or equal to <paramref name="value"/>.</summary>
    /// <inheritdoc cref="Eq(string, object)" />
    public RowQuery Gte(string column, object value) => Condition(column, "gte", FilterEncoding.Encode(value));

    /// <summary>Rows whose <paramref name="column"/> is less than <paramref name="value"/>.</summary>
    /// <inheritdoc cref="Eq(string, object)" />
    public RowQuery Lt(string column, object value) => Condition(column, "lt", FilterEncoding.Encode(value));

    /// <summary>Rows whose <paramref name="column"/> is less than or equal to <paramref name="value"/>.</summary>
    /// <inheritdoc cref="Eq(string, object)" />
    public RowQuery Lte(string column, object value) => Condition(column, "lte", FilterEncoding.Encode(value));

    /// <summary>Rows whose <paramref name="column"/> is one of <paramref name="values"/> (at least one; the server takes up to 100).</summary>
    /// <param name="column">The column.</param>
    /// <param name="values">The values.</param>
    public RowQuery In(string column, params IEnumerable<object> values) => Condition(column, "in", FilterEncoding.EncodeList(values));

    /// <summary>Rows whose text <paramref name="column"/> contains <paramref name="value"/> (case insensitive).</summary>
    /// <param name="column">The column.</param>
    /// <param name="value">The text to find.</param>
    public RowQuery Contains(string column, string value) => Condition(column, "contains", FilterEncoding.Encode(value));

    /// <summary>Rows whose <paramref name="column"/> is null (or, with <c>false</c>, is not).</summary>
    /// <param name="column">The column.</param>
    /// <param name="isNull">Whether to match null or not null.</param>
    public RowQuery IsNull(string column, bool isNull = true) => Condition(column, "is_null", isNull ? "true" : "false");

    /// <summary>Sorts by <paramref name="column"/>, after any earlier order (at most 3; rows tie break on <c>id</c>).</summary>
    /// <param name="column">The column.</param>
    public RowQuery OrderBy(string column)
    {
        ArgumentException.ThrowIfNullOrEmpty(column);
        return With(_state.WithOrder(column, false));
    }

    /// <summary>Sorts by <paramref name="column"/> from high to low, after any earlier order.</summary>
    /// <param name="column">The column.</param>
    public RowQuery OrderByDescending(string column)
    {
        ArgumentException.ThrowIfNullOrEmpty(column);
        return With(_state.WithOrder(column, true));
    }

    /// <summary>Rows per page (1 to 200; the server's default is 50).</summary>
    /// <param name="count">The page size.</param>
    public RowQuery Limit(int count) => With(_state with { Limit = count });

    /// <summary>Starts at a page's <see cref="Page{T}.NextCursor"/>; valid only with the filters, order and select that made it.</summary>
    /// <param name="cursor">The cursor.</param>
    public RowQuery Cursor(string cursor)
    {
        ArgumentException.ThrowIfNullOrEmpty(cursor);
        return With(_state with { Cursor = cursor });
    }

    /// <summary>One page of matching rows.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    public Task<Page<JsonObject>> PageAsync(CancellationToken cancellationToken = default) => Run.PageAsync(cancellationToken);

    /// <summary>Every matching row, page after page.</summary>
    /// <param name="cancellationToken">Cancels the walk.</param>
    public IAsyncEnumerable<JsonObject> ListAllAsync(CancellationToken cancellationToken = default) => Run.ListAllAsync(cancellationToken);

    /// <summary>How many rows match the filters (order, select, limit and cursor are not sent).</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    public Task<long> CountAsync(CancellationToken cancellationToken = default) => Run.CountAsync(cancellationToken);

    /// <summary>The row with this <paramref name="id"/>, or null when there is none or the caller may not read it.</summary>
    /// <param name="id">The row ID.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public Task<JsonObject?> FindAsync(string id, CancellationToken cancellationToken = default) => Run.FindAsync(id, cancellationToken);

    /// <summary>Creates one row and answers it, shaped by the select.</summary>
    /// <param name="values">The row's values.</param>
    /// <param name="idempotencyKey">Your idempotency key; the SDK makes one when you leave it out.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public Task<JsonObject> InsertAsync(JsonObject values, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        Run.InsertAsync(values, idempotencyKey, cancellationToken);

    /// <summary>Creates 1 to 1,000 rows in one request and answers them in input order.</summary>
    /// <param name="values">The rows' values.</param>
    /// <param name="idempotencyKey">Your idempotency key; the SDK makes one when you leave it out.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public Task<IReadOnlyList<JsonObject>> InsertManyAsync(IEnumerable<JsonObject> values, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        Run.InsertManyAsync(values, idempotencyKey, cancellationToken);

    /// <summary>Creates one row and answers only its ID: for tables the caller may create in but not read.</summary>
    /// <inheritdoc cref="InsertAsync(JsonObject, string?, CancellationToken)" />
    public Task<string> InsertIdAsync(JsonObject values, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        Run.InsertIdAsync(values, idempotencyKey, cancellationToken);

    /// <summary>Changes the row with this <paramref name="id"/> and answers it, shaped by the select.</summary>
    /// <param name="id">The row ID.</param>
    /// <param name="values">The values to change.</param>
    /// <param name="idempotencyKey">Your idempotency key; the SDK makes one when you leave it out.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public Task<JsonObject> UpdateAsync(string id, JsonObject values, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        Run.UpdateAsync(id, values, idempotencyKey, cancellationToken);

    /// <summary>Deletes the row with this <paramref name="id"/>.</summary>
    /// <param name="id">The row ID.</param>
    /// <param name="idempotencyKey">Your idempotency key; the SDK makes one when you leave it out.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public Task DeleteAsync(string id, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        Run.DeleteAsync(id, idempotencyKey, cancellationToken);

    /// <summary>The query a list sends, unset parts left out.</summary>
    public override string ToString() => QueryText.Of(_state);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

/// <summary>
/// A typed query on a table of a generated <c>OrvanoTypes.cs</c> (spec 0073, AC-9):
/// <c>orvano.Db.Table(Tables.Posts).Where(Tables.Posts.Published.Eq(true))</c>. Every method answers a new query; rows
/// come back as <typeparamref name="TRow"/>, and writes take <typeparamref name="TInsert"/> and <typeparamref name="TUpdate"/>.
/// </summary>
/// <typeparam name="TRow">The row it answers.</typeparam>
/// <typeparam name="TInsert">The values that create a row.</typeparam>
/// <typeparam name="TUpdate">The values that change a row.</typeparam>
public sealed class TableQuery<TRow, TInsert, TUpdate>
    where TInsert : RowInsert
    where TUpdate : RowUpdate
{
    private readonly RowService _row;
    private readonly OrvanoTable<TRow, TInsert, TUpdate> _table;
    private readonly QueryState _state;

    internal TableQuery(RowService row, OrvanoTable<TRow, TInsert, TUpdate> table, QueryState state)
    {
        _row = row;
        _table = table;
        _state = state;
    }

    private QueryRunner Run => new(_row, _state);

    private TableQuery<TRow, TInsert, TUpdate> With(QueryState state) => new(_row, _table, state);

    /// <summary>Rows matching <paramref name="filter"/>, after any earlier <c>Where</c>.</summary>
    /// <param name="filter">A condition from a typed column.</param>
    public TableQuery<TRow, TInsert, TUpdate> Where(OrvanoFilter<TRow> filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return With(_state.WithFilter(filter.Condition));
    }

    /// <summary>Sorts by <paramref name="column"/>, after any earlier order (at most 3; rows tie break on <c>id</c>).</summary>
    /// <typeparam name="TValue">The column's value.</typeparam>
    /// <param name="column">The column.</param>
    public TableQuery<TRow, TInsert, TUpdate> OrderBy<TValue>(OrvanoEqColumn<TRow, TValue> column)
    {
        ArgumentNullException.ThrowIfNull(column);
        return With(_state.WithOrder(column.Name, false));
    }

    /// <summary>Sorts by <paramref name="column"/> from high to low, after any earlier order.</summary>
    /// <typeparam name="TValue">The column's value.</typeparam>
    /// <param name="column">The column.</param>
    public TableQuery<TRow, TInsert, TUpdate> OrderByDescending<TValue>(OrvanoEqColumn<TRow, TValue> column)
    {
        ArgumentNullException.ThrowIfNull(column);
        return With(_state.WithOrder(column.Name, true));
    }

    /// <summary>Answers the row <paramref name="relation"/> points at in its property, as <c>key:column(*)</c>; at most 10 per query.</summary>
    /// <typeparam name="TTarget">The related row.</typeparam>
    /// <param name="relation">The relation from the table.</param>
    public TableQuery<TRow, TInsert, TUpdate> Expand<TTarget>(OrvanoRelation<TRow, TTarget> relation)
    {
        ArgumentNullException.ThrowIfNull(relation);
        var expansion = $"{relation.Key}:{relation.Column}(*)";
        return _state.Expansions.Contains(expansion) ? this : With(_state with { Expansions = [.. _state.Expansions, expansion] });
    }

    /// <summary>Rows per page (1 to 200; the server's default is 50).</summary>
    /// <param name="count">The page size.</param>
    public TableQuery<TRow, TInsert, TUpdate> Limit(int count) => With(_state with { Limit = count });

    /// <summary>Starts at a page's <see cref="Page{T}.NextCursor"/>; valid only with the filters, order and expansions that made it.</summary>
    /// <param name="cursor">The cursor.</param>
    public TableQuery<TRow, TInsert, TUpdate> Cursor(string cursor)
    {
        ArgumentException.ThrowIfNullOrEmpty(cursor);
        return With(_state with { Cursor = cursor });
    }

    /// <summary>One page of matching rows.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async Task<Page<TRow>> PageAsync(CancellationToken cancellationToken = default)
    {
        var page = await Run.PageAsync(cancellationToken).ConfigureAwait(false);
        return new Page<TRow>([.. page.Data.Select(_table.Decode)], page.NextCursor);
    }

    /// <summary>Every matching row, page after page.</summary>
    /// <param name="cancellationToken">Cancels the walk.</param>
    public async IAsyncEnumerable<TRow> ListAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var row in Run.ListAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return _table.Decode(row);
        }
    }

    /// <summary>How many rows match the filters (order, expansions, limit and cursor are not sent).</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    public Task<long> CountAsync(CancellationToken cancellationToken = default) => Run.CountAsync(cancellationToken);

    /// <summary>The row with this <paramref name="id"/>, or the default when there is none or the caller may not read it.</summary>
    /// <param name="id">The row ID.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async Task<TRow?> FindAsync(string id, CancellationToken cancellationToken = default) =>
        await Run.FindAsync(id, cancellationToken).ConfigureAwait(false) is { } found ? _table.Decode(found) : default;

    /// <summary>Creates one row and answers it.</summary>
    /// <param name="values">The row's values.</param>
    /// <param name="idempotencyKey">Your idempotency key; the SDK makes one when you leave it out.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async Task<TRow> InsertAsync(TInsert values, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        return _table.Decode(await Run.InsertAsync(values.ToJson(), idempotencyKey, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Creates 1 to 1,000 rows in one request and answers them in input order.</summary>
    /// <param name="values">The rows' values.</param>
    /// <param name="idempotencyKey">Your idempotency key; the SDK makes one when you leave it out.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async Task<IReadOnlyList<TRow>> InsertManyAsync(IEnumerable<TInsert> values, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var rows = await Run.InsertManyAsync([.. values.Select(v => v.ToJson())], idempotencyKey, cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(_table.Decode)];
    }

    /// <summary>Creates one row and answers only its ID: for tables the caller may create in but not read.</summary>
    /// <inheritdoc cref="InsertAsync(TInsert, string?, CancellationToken)" />
    public Task<string> InsertIdAsync(TInsert values, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        return Run.InsertIdAsync(values.ToJson(), idempotencyKey, cancellationToken);
    }

    /// <summary>Changes the row with this <paramref name="id"/> and answers it.</summary>
    /// <param name="id">The row ID.</param>
    /// <param name="values">The values to change.</param>
    /// <param name="idempotencyKey">Your idempotency key; the SDK makes one when you leave it out.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async Task<TRow> UpdateAsync(string id, TUpdate values, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        return _table.Decode(await Run.UpdateAsync(id, values.ToJson(), idempotencyKey, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Deletes the row with this <paramref name="id"/>.</summary>
    /// <param name="id">The row ID.</param>
    /// <param name="idempotencyKey">Your idempotency key; the SDK makes one when you leave it out.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public Task DeleteAsync(string id, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        Run.DeleteAsync(id, idempotencyKey, cancellationToken);

    /// <summary>The query a list sends, unset parts left out.</summary>
    public override string ToString() => QueryText.Of(_state);
}

/// <summary>A query's list parameters as text, for logs and tests.</summary>
internal static class QueryText
{
    public static string Of(QueryState state)
    {
        var parts = new List<string>();
        Add("filter", state.Filter);
        Add("sort", state.Sort);
        Add("select", state.SentSelect);
        Add("limit", state.Limit?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add("cursor", state.Cursor);
        return $"{state.Table}?{string.Join('&', parts)}";

        void Add(string name, string? value)
        {
            if (value is not null)
            {
                parts.Add($"{name}={Uri.EscapeDataString(value)}");
            }
        }
    }
}
