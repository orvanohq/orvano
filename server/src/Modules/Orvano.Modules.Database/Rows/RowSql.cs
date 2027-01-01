using System.Text;
using System.Text.Json;
using Npgsql;

namespace Orvano.Modules.Database.Rows;

/// <summary>A statement's parameters: each value is added here and only its placeholder reaches the SQL text.</summary>
internal sealed class SqlParameters
{
    public List<NpgsqlParameter> All { get; } = [];

    public int Count => All.Count;

    public string Add(RowColumn column, object? value)
    {
        All.Add(RowValues.Parameter(column, value));
        return RowValues.Placeholder(column, All.Count);
    }

    public string AddArray(RowColumn column, IReadOnlyList<object> values)
    {
        All.Add(RowValues.ArrayParameter(column, values));
        return RowValues.Placeholder(column, All.Count, array: true);
    }

    public string Add(NpgsqlParameter parameter)
    {
        All.Add(parameter);
        return "$" + All.Count;
    }

    public NpgsqlCommand Command(string sql, Infrastructure.Database.TenantTransaction transaction)
    {
        var command = new NpgsqlCommand(sql, transaction.Connection, transaction.Transaction);
        command.Parameters.AddRange(All.ToArray());
        return command;
    }
}

/// <summary>A row's values by column, in the table's column order (system columns first).</summary>
internal sealed class RowData
{
    private readonly Dictionary<RowColumn, object?> _values;

    public RowData(RowTable table, Dictionary<RowColumn, object?> values)
    {
        Table = table;
        _values = values;
    }

    public RowTable Table { get; }

    public Guid Id => (Guid)_values[Table.Id]!;

    public Guid? Owner => Table.Find("owner_id") is { } owner ? _values.GetValueOrDefault(owner) as Guid? : null;

    public object? this[RowColumn column] => _values.GetValueOrDefault(column);

    /// <summary>Every column in the wire format: an event's <c>row</c>.</summary>
    public JsonElement ToJson() => RowSql.Json(writer =>
    {
        writer.WriteStartObject();
        foreach (var column in Table.Columns)
        {
            writer.WritePropertyName(column.Name);
            RowValues.Write(writer, column, this[column]);
        }

        writer.WriteEndObject();
    });

    /// <summary>The selected fields (no expansions) in the wire format.</summary>
    public JsonElement Project(Selection selection) => RowSql.Json(writer =>
    {
        writer.WriteStartObject();
        foreach (var field in selection.Fields)
        {
            writer.WritePropertyName(field.Key);
            RowValues.Write(writer, field.Column, this[field.Column]);
        }

        writer.WriteEndObject();
    });
}

/// <summary>
/// The SQL of the Rows API (spec 0032, "SQL"). Every identifier comes from the schema document through
/// <see cref="RowColumn.Quoted"/> and <see cref="RowTable.Quoted"/>; every value is a parameter; the only text a request
/// adds is a fixed operator, sort direction or placeholder.
/// </summary>
internal static class RowSql
{
    public const int MaxParameters = 30_000;

    public static JsonElement Json(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }

        using var document = JsonDocument.Parse(buffer.ToArray(), ReadBack);
        return document.RootElement.Clone();
    }

    // A row holds json values up to RowValues.MaxJsonDepth levels deep, inside the row, an expansion and its list.
    private static readonly JsonDocumentOptions ReadBack = new() { MaxDepth = RowValues.MaxJsonDepth + 8 };

    public static JsonElement IdOnly(Guid id) => Json(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("id", id.ToString("D"));
        writer.WriteEndObject();
    });

    /// <summary>The conditions joined by AND, or <c>true</c>.</summary>
    public static string Where(IReadOnlyList<Condition> conditions, SqlParameters parameters)
    {
        if (conditions.Count == 0)
        {
            return "true";
        }

        return string.Join(" AND ", conditions.Select(condition =>
        {
            var column = "r." + condition.Column.Quoted;
            var infinite = InfiniteTime.Beside(condition.Value);
            return condition.Op switch
            {
                FilterOp.Eq when infinite is not null => $"{column} = ANY({parameters.AddArray(condition.Column, [condition.Value!, infinite])})",
                FilterOp.Neq when infinite is not null => $"{column} <> ALL({parameters.AddArray(condition.Column, [condition.Value!, infinite])})",
                FilterOp.Gte or FilterOp.Lt when infinite == InfiniteTime.Past => $"{column} {(condition.Op == FilterOp.Lt ? "<" : ">=")} {parameters.Add(condition.Column, infinite)}",
                FilterOp.Gt or FilterOp.Lte when infinite == InfiniteTime.Future => $"{column} {(condition.Op == FilterOp.Gt ? ">" : "<=")} {parameters.Add(condition.Column, infinite)}",
                FilterOp.Eq => $"{column} = {parameters.Add(condition.Column, condition.Value)}",
                FilterOp.Neq => $"{column} <> {parameters.Add(condition.Column, condition.Value)}",
                FilterOp.Gt => $"{column} > {parameters.Add(condition.Column, condition.Value)}",
                FilterOp.Gte => $"{column} >= {parameters.Add(condition.Column, condition.Value)}",
                FilterOp.Lt => $"{column} < {parameters.Add(condition.Column, condition.Value)}",
                FilterOp.Lte => $"{column} <= {parameters.Add(condition.Column, condition.Value)}",
                FilterOp.In => $"{column} = ANY({parameters.AddArray(condition.Column, [.. condition.List!, .. condition.List!.Select(InfiniteTime.Beside).OfType<InfiniteTime>()])})",
                FilterOp.Contains => $"{column} ILIKE '%' || {parameters.Add(condition.Column, EscapeLike((string)condition.Value!))} || '%' ESCAPE '\\'",
                FilterOp.IsNull => condition.IsNull ? $"{column} IS NULL" : $"{column} IS NOT NULL",
                _ => throw new InvalidOperationException("Unknown operator."),
            };
        }));
    }

    /// <summary>The sort keys with <c>id</c> last (ascending) unless already a key, so the order is total.</summary>
    public static IReadOnlyList<SortKey> Order(RowTable table, IReadOnlyList<SortKey> sort) =>
        sort.Any(k => k.Column.IsId) ? sort : [.. sort, new SortKey(table.Id, false)];

    public static string OrderBy(IReadOnlyList<SortKey> keys) =>
        string.Join(", ", keys.Select(k => $"r.{k.Column.Quoted} " + (k.Descending ? "DESC NULLS FIRST" : "ASC NULLS LAST")));

    /// <summary>
    /// The keyset predicate after the cursor's keys: the OR over each key of (earlier keys equal) AND (this key after),
    /// written per value so a <c>NULL</c> compares as the largest value and indexes stay usable.
    /// </summary>
    public static string Keyset(IReadOnlyList<SortKey> keys, IReadOnlyList<object?> after, SqlParameters parameters)
    {
        var branches = new List<string>();
        for (var i = 0; i < keys.Count; i++)
        {
            var parts = new List<string>();
            for (var j = 0; j < i; j++)
            {
                var column = "r." + keys[j].Column.Quoted;
                parts.Add(after[j] is null ? $"{column} IS NULL" : $"{column} = {parameters.Add(keys[j].Column, after[j])}");
            }

            var key = keys[i];
            var name = "r." + key.Column.Quoted;
            var value = after[i];
            string? next = (key.Descending, value is null) switch
            {
                (false, true) => null,
                (false, false) => $"({name} > {parameters.Add(key.Column, value)} OR {name} IS NULL)",
                (true, true) => $"{name} IS NOT NULL",
                (true, false) => $"{name} < {parameters.Add(key.Column, value)}",
            };
            if (next is null)
            {
                continue;
            }

            parts.Add(next);
            branches.Add("(" + string.Join(" AND ", parts) + ")");
        }

        return branches.Count == 0 ? "false" : "(" + string.Join(" OR ", branches) + ")";
    }

    /// <summary>Every column of a table, read as <see cref="RowValues.ReadExpression"/> reads it: a <c>RETURNING</c> list.</summary>
    public static string AllColumns(RowTable table, string alias) =>
        string.Join(", ", table.Columns.Select(c => RowValues.ReadExpression(alias, c)));

    public static RowData ReadAll(RowTable table, NpgsqlDataReader reader)
    {
        var values = new Dictionary<RowColumn, object?>();
        for (var i = 0; i < table.Columns.Count; i++)
        {
            values[table.Columns[i]] = RowValues.Read(table.Columns[i], reader, i);
        }

        return new RowData(table, values);
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
}

/// <summary>
/// A <c>SELECT</c> shape: the answered fields, each expansion as a lateral join under the caller's role, then the sort
/// keys (read for the cursor, answered only when selected). Reads each row into its answer and its keys.
/// </summary>
internal sealed class RowReadShape
{
    private readonly RowTable _table;
    private readonly Selection _selection;
    private readonly IReadOnlyList<SortKey> _keys;

    public RowReadShape(string schema, RowTable table, Selection selection, IReadOnlyList<SortKey> keys)
    {
        _table = table;
        _selection = selection;
        _keys = keys;
        var select = new List<string>();
        var joins = new StringBuilder();
        select.AddRange(selection.Fields.Select(f => RowValues.ReadExpression("r", f.Column)));
        for (var e = 0; e < selection.Expansions.Count; e++)
        {
            var expansion = selection.Expansions[e];
            var alias = $"\"e{e + 1}\"";
            var inner = new List<string> { "true AS \"p\"" };
            inner.AddRange(expansion.Fields.Select((f, i) => $"{RowValues.ReadExpression("x", f)} AS \"c{i}\""));
            joins.Append(System.Globalization.CultureInfo.InvariantCulture, $" LEFT JOIN LATERAL (SELECT {string.Join(", ", inner)} FROM {schema}.{expansion.Target.Quoted} AS x WHERE x.\"id\" = r.{expansion.Column.Quoted}) AS {alias} ON true");
            select.Add($"{alias}.\"p\"");
            select.AddRange(expansion.Fields.Select((_, i) => $"{alias}.\"c{i}\""));
        }

        select.AddRange(keys.Select(k => RowValues.ReadExpression("r", k.Column)));
        From = $"SELECT {string.Join(", ", select)} FROM {schema}.{table.Quoted} AS r{joins}";
    }

    /// <summary><c>SELECT … FROM … AS r</c> with the joins; the caller adds <c>WHERE</c>, <c>ORDER BY</c> and <c>LIMIT</c>.</summary>
    public string From { get; }

    public (JsonElement Row, object?[] Keys) Read(NpgsqlDataReader reader)
    {
        var ordinal = 0;
        var row = RowSql.Json(writer =>
        {
            writer.WriteStartObject();
            foreach (var field in _selection.Fields)
            {
                writer.WritePropertyName(field.Key);
                RowValues.Write(writer, field.Column, RowValues.Read(field.Column, reader, ordinal++));
            }

            foreach (var expansion in _selection.Expansions)
            {
                writer.WritePropertyName(expansion.Key);
                var present = !reader.IsDBNull(ordinal++);
                if (!present)
                {
                    writer.WriteNullValue();
                    ordinal += expansion.Fields.Count;
                    continue;
                }

                writer.WriteStartObject();
                foreach (var field in expansion.Fields)
                {
                    writer.WritePropertyName(field.Name);
                    RowValues.Write(writer, field, RowValues.Read(field, reader, ordinal++));
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        });

        var keys = new object?[_keys.Count];
        for (var i = 0; i < _keys.Count; i++)
        {
            keys[i] = RowValues.Read(_keys[i].Column, reader, ordinal++);
        }

        return (row, keys);
    }

    public RowTable Table => _table;
}
