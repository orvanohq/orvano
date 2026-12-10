using Orvano.Contracts;
using Orvano.Infrastructure.Permissions;

namespace Orvano.Modules.Realtime.Dispatch;

/// <summary>
/// One project's tables as realtime checks them (spec 0042, "Permission check"): each table's parsed read rules and
/// columns, read from <see cref="ISchemaOverview"/> at one epoch of the project entry. A read list that does not parse
/// leaves the table closed to every caller under rules.
/// </summary>
internal sealed class ProjectRules
{
    private ProjectRules(long epoch, int version, IReadOnlyDictionary<string, TableRules> tables, IReadOnlyList<string> unparsable)
    {
        Epoch = epoch;
        Version = version;
        Tables = tables;
        Unparsable = unparsable;
    }

    /// <summary>The project entry's epoch when the schema was read.</summary>
    public long Epoch { get; }

    /// <summary>The schema version read.</summary>
    public int Version { get; }

    /// <summary>The tables by name.</summary>
    public IReadOnlyDictionary<string, TableRules> Tables { get; }

    /// <summary>Tables whose read list did not parse (logged once per load).</summary>
    public IReadOnlyList<string> Unparsable { get; }

    public static ProjectRules From(SchemaSummary schema, long epoch)
    {
        ArgumentNullException.ThrowIfNull(schema);
        var tables = new Dictionary<string, TableRules>(StringComparer.Ordinal);
        var unparsable = new List<string>();
        foreach (var table in schema.Tables)
        {
            PermissionRules? rules;
            try
            {
                rules = PermissionRules.Parse(table.Read, [], [], []);
            }
            catch (InvalidOperationException)
            {
                rules = null;
                unparsable.Add(table.Name);
            }

            tables[table.Name] = new TableRules(table.Name, rules, table.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal));
        }

        return new ProjectRules(epoch, schema.Version, tables, unparsable);
    }
}

/// <summary>One table: its read rules (null when they did not parse) and its columns.</summary>
internal sealed record TableRules(string Name, PermissionRules? Rules, IReadOnlyDictionary<string, ColumnSummary> Fields)
{
    /// <summary>Whether the caller may subscribe: a bypass caller always; under rules, only when the read list is not empty.</summary>
    public bool OpenTo(PermissionCaller caller) => caller.Bypass || Rules is { Read.Count: > 0 };

    /// <summary>Whether the caller may read a row with this owner. Unparsed rules refuse everyone under rules.</summary>
    public bool CanRead(PermissionCaller caller, Guid? owner) => caller.Bypass || (Rules?.CanRead(caller, owner) ?? false);
}
