using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// A short summary of a project's databases and tables for other modules (spec 0035, spec 0094): what the MCP overview
/// shows and what realtime checks. Implemented by the
/// Database module, read under the project wall; it checks no caller.
/// </summary>
public interface ISchemaOverview
{
    /// <summary>
    /// Every database of the project (spec 0094, AC-18): <c>default</c> first, then the others by name, each with its
    /// schema version, when it last changed, and each table with its column names and rules.
    /// </summary>
    /// <param name="projectId">The project.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyList<DatabaseSummary>> GetAsync(ProjectId projectId, CancellationToken cancellationToken);
}

/// <summary>One database of a project in short (spec 0094).</summary>
/// <param name="Id">The database's ID.</param>
/// <param name="Name">Its name, <c>default</c> for the project's own.</param>
/// <param name="Type">Its type, <c>postgres</c>.</param>
/// <param name="Version">Its schema version, 0 before the first migration.</param>
/// <param name="UpdatedAt">When its last migration applied, or null.</param>
/// <param name="Tables">Its tables, in the schema document's order.</param>
public sealed record DatabaseSummary(DatabaseId Id, string Name, string Type, int Version, DateTimeOffset? UpdatedAt, IReadOnlyList<TableSummary> Tables);

/// <summary>One table in short.</summary>
/// <param name="Name">The table name.</param>
/// <param name="Columns">Its column names in the document's order, system columns included.</param>
/// <param name="Read">Who may read rows; empty allows nobody under rules.</param>
/// <param name="Create">Who may create rows.</param>
/// <param name="Update">Who may update rows.</param>
/// <param name="Delete">Who may delete rows.</param>
/// <param name="Fields">Each column with its type, aligned with <paramref name="Columns"/> (spec 0042).</param>
public sealed record TableSummary(string Name, IReadOnlyList<string> Columns, IReadOnlyList<string> Read, IReadOnlyList<string> Create,
    IReadOnlyList<string> Update, IReadOnlyList<string> Delete, IReadOnlyList<ColumnSummary> Fields);

/// <summary>One column in short (spec 0042, for realtime filters).</summary>
/// <param name="Name">The column name.</param>
/// <param name="Type">Its type: <c>text</c>, <c>integer</c>, <c>decimal</c>, <c>boolean</c>, <c>datetime</c>, <c>json</c>,
/// <c>enum</c>, <c>file</c>, <c>relation</c>, or for the system columns <c>id</c>, <c>owner_id</c>, <c>created_at</c> and
/// <c>updated_at</c> the column's own name.</param>
/// <param name="Required">Whether the column is required (never null).</param>
/// <param name="Values">An <c>enum</c> column's values in order; otherwise empty.</param>
public sealed record ColumnSummary(string Name, string Type, bool Required, IReadOnlyList<string> Values);
