using System.ComponentModel.DataAnnotations;
using Orvano.Modules.Database.Rows;

namespace Orvano.Modules.Database.Transactions;

/// <summary>What one step of a server transaction does (spec 0038).</summary>
internal enum DbTransactionOp
{
    /// <summary>Create one row from <c>data</c>.</summary>
    Create,

    /// <summary>Create 1 to 1,000 rows from <c>rows</c>.</summary>
    CreateMany,

    /// <summary>Update one row with <c>data</c>.</summary>
    Update,

    /// <summary>Delete one row.</summary>
    Delete,
}

/// <summary>
/// A server transaction (spec 0038): 1 to 100 row changes on any of the project's tables, run in order in one database
/// transaction, so all of them happen or none do.
/// </summary>
internal sealed class DbTransactionRequest
{
    /// <summary>The steps, run in order: 1 to 100, touching at most 1,000 rows in all.</summary>
    [Required]
    public required IReadOnlyList<DbTransactionStep> Steps { get; init; }
}

/// <summary>
/// One step of a server transaction. Every op takes <c>op</c> and <c>table</c>; <c>create</c> takes <c>data</c> and may
/// take <c>ref</c> and <c>select</c>; <c>create_many</c> takes <c>rows</c> and may take <c>select</c>; <c>update</c>
/// takes one of <c>row_id</c> or <c>row_ref</c> and <c>data</c>, and may take <c>filter</c> and <c>select</c>;
/// <c>delete</c> takes one of <c>row_id</c> or <c>row_ref</c> and may take <c>filter</c>. Any other field is refused.
/// </summary>
internal sealed class DbTransactionStep
{
    /// <summary>What the step does: <c>create</c>, <c>create_many</c>, <c>update</c> or <c>delete</c>.</summary>
    [Required]
    public required DbTransactionOp Op { get; init; }

    /// <summary>The table the step changes.</summary>
    [Required]
    public required string Table { get; init; }

    /// <summary>
    /// A <c>create</c> step only: a name for the new row, 1 to 63 lowercase letters, digits and underscores starting
    /// with a letter, unique in the transaction. A later step names it in <c>row_ref</c>, or in a relation column's value
    /// (the docs page shows the marker).
    /// </summary>
    public string? Ref { get; init; }

    /// <summary>An <c>update</c> or <c>delete</c> step: the ID of the row to change. Send this or <c>row_ref</c>.</summary>
    public Guid? RowId { get; init; }

    /// <summary>An <c>update</c> or <c>delete</c> step: the <c>ref</c> of an earlier <c>create</c> step on the same table. Send this or <c>row_id</c>.</summary>
    public string? RowRef { get; init; }

    /// <summary>A <c>create</c> or <c>update</c> step: the columns to write, as the Rows API takes them.</summary>
    public DbRow? Data { get; init; }

    /// <summary>A <c>create_many</c> step: 1 to 1,000 rows to create.</summary>
    public IReadOnlyList<DbRow>? Rows { get; init; }

    /// <summary>
    /// An <c>update</c> or <c>delete</c> step: conditions in the Rows API's filter grammar that the row must still
    /// match when the step locks it, else the transaction stops with <c>db.condition_failed</c> and nothing changes.
    /// </summary>
    public string? Filter { get; init; }

    /// <summary>A <c>create</c>, <c>create_many</c> or <c>update</c> step: the fields to answer, in the Rows API's select grammar.</summary>
    public string? Select { get; init; }
}

/// <summary>The answer of a server transaction that committed: one result per step, in step order.</summary>
/// <param name="Results">The steps' results.</param>
internal sealed record DbTransactionResult(IReadOnlyList<DbTransactionStepResult> Results);

/// <summary>
/// What one step did. <c>create</c> and <c>update</c> answer <c>row</c> (shaped by <c>select</c>, or only its ID when you
/// may create but not read it); <c>create_many</c> answers <c>rows</c> in input order; <c>delete</c> answers <c>row</c>
/// holding only the deleted row's ID. The other field is <c>null</c>.
/// </summary>
/// <param name="Op">The step's op.</param>
/// <param name="Table">The step's table.</param>
/// <param name="Row">The created, updated or deleted row, or <see langword="null"/> for <c>create_many</c>.</param>
/// <param name="Rows">The created rows of <c>create_many</c>, or <see langword="null"/> for the other ops.</param>
internal sealed record DbTransactionStepResult(DbTransactionOp Op, string Table, DbRow? Row, IReadOnlyList<DbRow>? Rows);
