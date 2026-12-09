using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// A short summary of a project's tables for other modules (spec 0035): what the MCP overview shows. Implemented by the
/// Database module, read under the project wall; it checks no caller.
/// </summary>
public interface ISchemaOverview
{
    /// <summary>The project's schema version, when it last changed, and each table with its column names and rules.</summary>
    /// <param name="projectId">The project.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<SchemaSummary> GetAsync(ProjectId projectId, CancellationToken cancellationToken);
}

/// <summary>A project's schema in short.</summary>
/// <param name="Version">The schema version, 0 before the first migration.</param>
/// <param name="UpdatedAt">When the last migration applied, or null.</param>
/// <param name="Tables">The tables, in the schema document's order.</param>
public sealed record SchemaSummary(int Version, DateTimeOffset? UpdatedAt, IReadOnlyList<TableSummary> Tables);

/// <summary>One table in short.</summary>
/// <param name="Name">The table name.</param>
/// <param name="Columns">Its column names in the document's order, system columns included.</param>
/// <param name="Read">Who may read rows; empty allows nobody under rules.</param>
/// <param name="Create">Who may create rows.</param>
/// <param name="Update">Who may update rows.</param>
/// <param name="Delete">Who may delete rows.</param>
public sealed record TableSummary(string Name, IReadOnlyList<string> Columns, IReadOnlyList<string> Read, IReadOnlyList<string> Create,
    IReadOnlyList<string> Update, IReadOnlyList<string> Delete);
