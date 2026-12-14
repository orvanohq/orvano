using System.Text.Json.Nodes;

namespace Orvano.Sdk;

/// <summary>
/// A table of a generated <c>OrvanoTypes.cs</c> (spec 0073, AC-11): its name and how to read its row. Pass one to
/// <c>orvano.Db.Table(Tables.Posts)</c>.
/// </summary>
/// <typeparam name="TRow">The row it answers.</typeparam>
/// <typeparam name="TInsert">The values that create a row.</typeparam>
/// <typeparam name="TUpdate">The values that change a row.</typeparam>
public abstract class OrvanoTable<TRow, TInsert, TUpdate>
    where TInsert : RowInsert
    where TUpdate : RowUpdate
{
    /// <summary>A table named <paramref name="name"/>.</summary>
    /// <param name="name">The table's name in the schema.</param>
    protected OrvanoTable(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
    }

    /// <summary>The table's name in the schema.</summary>
    public string Name { get; }

    /// <summary>Reads one row as the API answers it. Throws <see cref="FormatException"/> naming the table and column.</summary>
    /// <param name="json">The row.</param>
    public abstract TRow Decode(JsonObject json);
}

/// <summary>One condition on rows of <typeparamref name="TRow"/>, made by a typed column: <c>Tables.Posts.Views.Gt(10)</c>.</summary>
/// <typeparam name="TRow">The row the condition tests.</typeparam>
public sealed class OrvanoFilter<TRow>
{
    internal OrvanoFilter(string condition) => Condition = condition;

    /// <summary>The condition as the <c>filter</c> grammar writes it, such as <c>views.gt.10</c>.</summary>
    public string Condition { get; }

    /// <inheritdoc />
    public override string ToString() => Condition;
}

/// <summary>A column of <typeparamref name="TRow"/> holding <typeparamref name="TValue"/>. Every column can be tested for null; a <c>json</c> column only that.</summary>
/// <typeparam name="TRow">The row it belongs to.</typeparam>
/// <typeparam name="TValue">The value a filter on it takes.</typeparam>
public class OrvanoColumn<TRow, TValue>
{
    /// <summary>The column <paramref name="name"/>; <paramref name="required"/> says whether it never holds null.</summary>
    /// <param name="name">The column's name in the schema.</param>
    /// <param name="required">Whether the column never holds null.</param>
    public OrvanoColumn(string name, bool required)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
        Required = required;
    }

    /// <summary>The column's name in the schema.</summary>
    public string Name { get; }

    /// <summary>Whether the column never holds null.</summary>
    public bool Required { get; }

    /// <summary>Rows whose column is null (or, with <c>false</c>, is not).</summary>
    /// <param name="isNull">Whether to match null or not null.</param>
    public OrvanoFilter<TRow> IsNull(bool isNull = true) => new($"{Name}.is_null.{(isNull ? "true" : "false")}");

    /// <summary>A condition with an operator and one value.</summary>
    private protected OrvanoFilter<TRow> Op(string op, TValue value) => new($"{Name}.{op}.{FilterEncoding.Encode(value)}");
}

/// <summary>A column that can be compared for equality and ordered: every kind but <c>json</c>.</summary>
/// <typeparam name="TRow">The row it belongs to.</typeparam>
/// <typeparam name="TValue">The value a filter on it takes.</typeparam>
public class OrvanoEqColumn<TRow, TValue> : OrvanoColumn<TRow, TValue>
{
    /// <inheritdoc cref="OrvanoColumn{TRow, TValue}(string, bool)" />
    public OrvanoEqColumn(string name, bool required)
        : base(name, required)
    {
    }

    /// <summary>Rows whose column equals <paramref name="value"/>.</summary>
    /// <param name="value">The value.</param>
    public OrvanoFilter<TRow> Eq(TValue value) => Op("eq", value);

    /// <summary>Rows whose column differs from <paramref name="value"/>.</summary>
    /// <param name="value">The value.</param>
    public OrvanoFilter<TRow> Neq(TValue value) => Op("neq", value);

    /// <summary>Rows whose column is one of <paramref name="values"/> (at least one; the server takes up to 100).</summary>
    /// <param name="values">The values.</param>
    public OrvanoFilter<TRow> In(params IEnumerable<TValue> values) => new($"{Name}.in.{FilterEncoding.EncodeList(values)}");
}

/// <summary>A column with an order: every kind but <c>boolean</c>, <c>json</c>, <c>owner_id</c> and <c>file</c>.</summary>
/// <typeparam name="TRow">The row it belongs to.</typeparam>
/// <typeparam name="TValue">The value a filter on it takes.</typeparam>
public class OrvanoCompareColumn<TRow, TValue> : OrvanoEqColumn<TRow, TValue>
{
    /// <inheritdoc cref="OrvanoColumn{TRow, TValue}(string, bool)" />
    public OrvanoCompareColumn(string name, bool required)
        : base(name, required)
    {
    }

    /// <summary>Rows whose column is greater than <paramref name="value"/>.</summary>
    /// <param name="value">The value.</param>
    public OrvanoFilter<TRow> Gt(TValue value) => Op("gt", value);

    /// <summary>Rows whose column is greater than or equal to <paramref name="value"/>.</summary>
    /// <param name="value">The value.</param>
    public OrvanoFilter<TRow> Gte(TValue value) => Op("gte", value);

    /// <summary>Rows whose column is less than <paramref name="value"/>.</summary>
    /// <param name="value">The value.</param>
    public OrvanoFilter<TRow> Lt(TValue value) => Op("lt", value);

    /// <summary>Rows whose column is less than or equal to <paramref name="value"/>.</summary>
    /// <param name="value">The value.</param>
    public OrvanoFilter<TRow> Lte(TValue value) => Op("lte", value);
}

/// <summary>A <c>text</c> column, which can also be searched.</summary>
/// <typeparam name="TRow">The row it belongs to.</typeparam>
public class OrvanoTextColumn<TRow> : OrvanoCompareColumn<TRow, string>
{
    /// <inheritdoc cref="OrvanoColumn{TRow, TValue}(string, bool)" />
    public OrvanoTextColumn(string name, bool required)
        : base(name, required)
    {
    }

    /// <summary>Rows whose column contains <paramref name="value"/> (case insensitive).</summary>
    /// <param name="value">The text to find.</param>
    public OrvanoFilter<TRow> Contains(string value) => Op("contains", value);
}

/// <summary>A relation column of <typeparamref name="TRow"/> whose row of <typeparamref name="TTarget"/> a query can expand.</summary>
/// <typeparam name="TRow">The row holding the relation.</typeparam>
/// <typeparam name="TTarget">The related row.</typeparam>
public sealed class OrvanoRelation<TRow, TTarget>
{
    /// <summary>The relation <paramref name="column"/> and the <paramref name="key"/> its row is answered under.</summary>
    /// <param name="column">The relation column, such as <c>author_id</c>.</param>
    /// <param name="key">The key the related row is answered under, such as <c>author</c>.</param>
    public OrvanoRelation(string column, string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(column);
        ArgumentException.ThrowIfNullOrEmpty(key);
        Column = column;
        Key = key;
    }

    /// <summary>The relation column, such as <c>author_id</c>.</summary>
    public string Column { get; }

    /// <summary>The key the related row is answered under, such as <c>author</c>.</summary>
    public string Key { get; }
}

/// <summary>The values that create a row: only the properties assigned are sent, <c>null</c> included (spec 0073, AC-12).</summary>
public abstract class RowInsert
{
    /// <summary>The body to send. Throws <see cref="ArgumentException"/> for a required column assigned null.</summary>
    public abstract JsonObject ToJson();
}

/// <summary>The values that change a row: only the properties assigned are sent; one assigned <c>null</c> is cleared.</summary>
public abstract class RowUpdate
{
    /// <summary>The body to send. Throws <see cref="ArgumentException"/> for a required column assigned null.</summary>
    public abstract JsonObject ToJson();
}
