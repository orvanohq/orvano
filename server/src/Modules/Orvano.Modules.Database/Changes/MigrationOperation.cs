using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace Orvano.Modules.Database.Changes;

/// <summary>
/// One schema change (spec 0028, "Operations"): a <c>type</c> plus the fields that type takes. Every other field must be
/// left out or <see langword="null"/>. A plan answers each operation with every field, <see langword="null"/> where unused.
/// </summary>
internal sealed record MigrationOperation
{
    /// <summary>
    /// <c>create_table</c>, <c>rename_table</c>, <c>drop_table</c>, <c>add_column</c>, <c>rename_column</c>,
    /// <c>alter_column</c>, <c>drop_column</c>, <c>create_index</c>, <c>drop_index</c> or <c>set_rules</c>.
    /// </summary>
    [Required]
    public required string Type { get; init; }

    /// <summary>The table the operation works on. Every type takes it.</summary>
    public string? Table { get; init; }

    /// <summary>The new name, for <c>rename_table</c> and <c>rename_column</c>.</summary>
    public string? NewName { get; init; }

    /// <summary>The column, for <c>add_column</c>, <c>rename_column</c>, <c>alter_column</c> and <c>drop_column</c>.</summary>
    public string? Column { get; init; }

    /// <summary>
    /// The column's type, for <c>add_column</c>: <c>text</c>, <c>integer</c>, <c>decimal</c>, <c>boolean</c>,
    /// <c>datetime</c>, <c>json</c>, <c>enum</c>, <c>file</c> or <c>relation</c>.
    /// </summary>
    public string? ColumnType { get; init; }

    /// <summary>Whether the column refuses <c>null</c>. <c>add_column</c> defaults to false; in <c>alter_column</c>, null leaves it.</summary>
    public bool? Required { get; init; }

    /// <summary>
    /// The default as JSON of the column's type: a string for text, enum, decimal (its digits) and datetime (ISO 8601
    /// with an offset, or <c>"now"</c>), a whole number for integer, true or false, or any JSON value for json. Null
    /// means none (in <c>alter_column</c>, unchanged). File and relation columns take none.
    /// </summary>
    public JsonElement? Default { get; init; }

    /// <summary>In <c>alter_column</c> only: true removes the default. Not together with <c>default</c>.</summary>
    public bool? DropDefault { get; init; }

    /// <summary>An enum column's allowed values: 1 to 100 distinct strings.</summary>
    public IReadOnlyList<string>? Values { get; init; }

    /// <summary>The table a relation column points at.</summary>
    public string? References { get; init; }

    /// <summary>What a relation does when the row it points at is deleted: <c>restrict</c> (default), <c>cascade</c> or <c>set_null</c>.</summary>
    public string? OnDelete { get; init; }

    /// <summary>
    /// The bucket a file column's values name (spec 0051): required by <c>add_column</c> of a file column, changeable by
    /// <c>alter_column</c>. The bucket must exist in the project.
    /// </summary>
    public string? Bucket { get; init; }

    /// <summary>
    /// What deleting a row does to a file column's file (spec 0051): <c>keep</c> (default) or <c>delete</c>, which deletes
    /// the file when the deleting caller may delete it.
    /// </summary>
    public string? OnRowDelete { get; init; }

    /// <summary>Whether the column (<c>add_column</c>) or the index (<c>create_index</c>) refuses duplicates. Defaults to false.</summary>
    public bool? Unique { get; init; }

    /// <summary>The columns of a <c>create_index</c>, in order: 1 to 8.</summary>
    public IReadOnlyList<string>? Columns { get; init; }

    /// <summary>The index name, for <c>drop_index</c>.</summary>
    public string? Index { get; init; }

    /// <summary>
    /// The permission rules, for <c>set_rules</c> (spec 0030): each action left out or null keeps its list, an empty
    /// list allows nothing. A plan answers all four lists.
    /// </summary>
    public TableRulesChange? Rules { get; init; }
}

/// <summary>
/// The rules a <c>set_rules</c> operation sets (spec 0030, AC-1): for each action, the principals that may do it
/// (<c>any</c>, <c>guests</c>, <c>users</c>, <c>owner</c>, <c>user:usr_…</c>, <c>label:&lt;label&gt;</c>), at most 50.
/// Null keeps the action's current list; an empty list allows nothing.
/// </summary>
internal sealed record TableRulesChange
{
    /// <summary>Who may read rows.</summary>
    public IReadOnlyList<string>? Read { get; init; }

    /// <summary>Who may create rows.</summary>
    public IReadOnlyList<string>? Create { get; init; }

    /// <summary>Who may update rows; they must also be allowed to read them.</summary>
    public IReadOnlyList<string>? Update { get; init; }

    /// <summary>Who may delete rows; they must also be allowed to read them.</summary>
    public IReadOnlyList<string>? Delete { get; init; }

    /// <summary>All four lists of <paramref name="rules"/>, as a plan answers them.</summary>
    public static TableRulesChange From(Schema.TableRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return new() { Read = rules.Read, Create = rules.Create, Update = rules.Update, Delete = rules.Delete };
    }
}

/// <summary>The body of <c>migration.plan</c>.</summary>
internal sealed class PlanMigrationRequest
{
    /// <summary>A note for people, 1 to 200 characters.</summary>
    public string? Description { get; init; }

    /// <summary>The changes, in the order they run: 1 to 500 operations.</summary>
    [Required]
    public required IReadOnlyList<MigrationOperation> Operations { get; init; }
}

/// <summary>The body of <c>migration.apply</c>.</summary>
internal sealed class ApplyMigrationRequest
{
    /// <summary>
    /// The names the plan's <c>confirm</c> lists (<c>posts</c>, <c>posts.title</c>), exactly, in any order. Needed only
    /// when the plan drops something.
    /// </summary>
    public IReadOnlyList<string>? Confirm { get; init; }

    /// <summary>
    /// Why, in the caller's words, for the person who decides when this apply must wait for approval (spec 0061): 1 to
    /// 500 characters after trimming, no control characters but a line feed. Kept only when an approval is made; shown
    /// to the person as the agent's own words.
    /// </summary>
    public string? Reason { get; init; }
}

/// <summary>The operation types, by wire name.</summary>
internal static class OperationTypes
{
    public const string CreateTable = "create_table";
    public const string RenameTable = "rename_table";
    public const string DropTable = "drop_table";
    public const string AddColumn = "add_column";
    public const string RenameColumn = "rename_column";
    public const string AlterColumn = "alter_column";
    public const string DropColumn = "drop_column";
    public const string CreateIndex = "create_index";
    public const string DropIndex = "drop_index";
    public const string SetRules = "set_rules";

    public static IReadOnlyList<string> All { get; } =
        [CreateTable, RenameTable, DropTable, AddColumn, RenameColumn, AlterColumn, DropColumn, CreateIndex, DropIndex, SetRules];
}
