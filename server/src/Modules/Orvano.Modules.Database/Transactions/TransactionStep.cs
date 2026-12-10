using System.Text.Json;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Database.Rows;

namespace Orvano.Modules.Database.Transactions;

/// <summary>
/// One step of a server transaction in memory (spec 0038, "In memory step"): what the body said, the IDs made for the
/// rows it creates, and, once checked against the schema, its table, inputs, guard and selection.
/// </summary>
internal sealed class TransactionStep
{
    public required int Index { get; init; }

    public required DbTransactionOp Op { get; init; }

    public required string TableName { get; init; }

    public string? Ref { get; init; }

    /// <summary>The row an update or delete changes: <c>row_id</c>, or the made ID of the <c>row_ref</c> step.</summary>
    public Guid? RowId { get; set; }

    /// <summary>The index of the step <c>row_ref</c> names, if any.</summary>
    public int? RowRefStep { get; init; }

    public JsonElement Data { get; init; }

    public JsonElement Rows { get; init; }

    public string? Filter { get; init; }

    public string? Select { get; init; }

    /// <summary>The IDs of the rows this step creates, in input order (spec 0038, AC-6).</summary>
    public IReadOnlyList<Guid> MadeIds { get; set; } = [];

    /// <summary>How many rows the step touches: its row count for <c>create_many</c>, else 1.</summary>
    public int RowCount => Op == DbTransactionOp.CreateMany ? Rows.GetArrayLength() : 1;

    public RowTable Table { get; set; } = null!;

    public IReadOnlyList<RowInput> Inputs { get; set; } = [];

    public IReadOnlyList<Condition>? Guard { get; set; }

    public Selection Selection { get; set; } = null!;

    public RowAction Action => Op switch
    {
        DbTransactionOp.Create or DbTransactionOp.CreateMany => RowAction.Create,
        DbTransactionOp.Update => RowAction.Update,
        _ => RowAction.Delete,
    };

    /// <summary>The step's field path: <c>steps[i]</c>.</summary>
    public string Path => $"steps[{Index}]";

    /// <summary>
    /// How a problem names the step (spec 0038, AC-4): <c>Step i (op table)</c>, with <c>a table</c> in place of a name
    /// that breaks the name rule, so a hostile name is never echoed.
    /// </summary>
    public string Label => $"Step {Index} ({OpName(Op)} {(RowRequests.IsTableName(TableName) ? TableName : "a table")})";

    public static string OpName(DbTransactionOp op) => op switch
    {
        DbTransactionOp.Create => "create",
        DbTransactionOp.CreateMany => "create_many",
        DbTransactionOp.Update => "update",
        _ => "delete",
    };

    public static DbTransactionOp? OpOf(string? text) => text switch
    {
        "create" => DbTransactionOp.Create,
        "create_many" => DbTransactionOp.CreateMany,
        "update" => DbTransactionOp.Update,
        "delete" => DbTransactionOp.Delete,
        _ => null,
    };

    /// <summary>Whether this caller could ever make the step's change on its table (spec 0032, AC-25).</summary>
    public bool CanEver(PermissionCaller caller) => TableAccess.CanEver(Table.Rules, caller, Action);
}
