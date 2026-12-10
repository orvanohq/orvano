using System.ComponentModel.DataAnnotations;
using Orvano.Infrastructure.Api.Contract;

namespace Orvano.Modules.Database.Sql;

/// <summary>The body of <c>sql_query.run</c> (spec 0039, AC-6).</summary>
internal sealed class DbSqlRequest
{
    /// <summary>One query that starts with SELECT, WITH, VALUES or TABLE, with no semicolon inside it: 1 to 100,000 characters.</summary>
    [Required]
    [StringLength(SqlRunner.MaxSqlLength, MinimumLength = 1)]
    public required string Sql { get; init; }

    /// <summary>The most rows to return: 1 to 1,000, default 500.</summary>
    [Range(1, SqlRunner.MaxRowsLimit)]
    public int? MaxRows { get; init; }
}

/// <summary>A console query's result (spec 0039, AC-6).</summary>
/// <param name="Columns">The result's columns, in order, duplicates kept.</param>
/// <param name="Rows">The rows: one array per row of each value's Postgres text form, or <c>null</c>, in column order.</param>
/// <param name="RowCount">The number of rows returned: the length of <c>rows</c>.</param>
/// <param name="Truncated">Whether the query had more rows than were returned, because of <c>max_rows</c> or the size cap.</param>
/// <param name="ValuesTruncated">Whether any value was cut at 10,000 characters.</param>
/// <param name="DurationMs">Whole milliseconds of the query's run; 0 on a dry run.</param>
internal sealed record DbSqlResult(
    IReadOnlyList<DbSqlColumn> Columns,
    [property: NullableCells] IReadOnlyList<IReadOnlyList<string?>> Rows,
    int RowCount,
    bool Truncated,
    bool ValuesTruncated,
    long DurationMs);

/// <summary>One column of a console query's result.</summary>
/// <param name="Name">The column's name as Postgres names it, such as <c>title</c> or <c>?column?</c>.</param>
/// <param name="Type">The column's type, without modifiers, such as <c>text</c>, <c>integer</c> or <c>timestamp with time zone</c>.</param>
internal sealed record DbSqlColumn(string Name, string Type);
