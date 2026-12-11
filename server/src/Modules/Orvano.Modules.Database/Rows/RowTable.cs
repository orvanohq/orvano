using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Database.Changes;
using Orvano.Modules.Database.Schema;

namespace Orvano.Modules.Database.Rows;

/// <summary>How a column's values cross the wire (spec 0032, AC-3). System columns map by name, not by their document type.</summary>
internal enum ValueKind
{
    Text,
    Integer,
    Decimal,
    Boolean,
    Datetime,
    Json,
    Enum,
    Uuid,
    Owner,

    /// <summary>A file column (spec 0051): a UUID stored, <c>fil_</c> text on the wire.</summary>
    File,
}

/// <summary>One column of a table as the Rows API sees it. Immutable.</summary>
internal sealed class RowColumn
{
    public RowColumn(ColumnModel model)
    {
        Model = model;
        Kind = model.Name switch
        {
            "id" when model.System => ValueKind.Uuid,
            "created_at" or "updated_at" when model.System => ValueKind.Datetime,
            "owner_id" when model.System => ValueKind.Owner,
            _ => model.Type switch
            {
                ColumnType.Text => ValueKind.Text,
                ColumnType.Integer => ValueKind.Integer,
                ColumnType.Decimal => ValueKind.Decimal,
                ColumnType.Boolean => ValueKind.Boolean,
                ColumnType.Datetime => ValueKind.Datetime,
                ColumnType.Json => ValueKind.Json,
                ColumnType.Enum => ValueKind.Enum,
                ColumnType.File => ValueKind.File,
                ColumnType.Relation or ColumnType.Uuid => ValueKind.Uuid,
                _ => throw new InvalidOperationException($"The column {model.Name} has an unknown type."),
            },
        };
        Quoted = SqlText.Quote(model.Name);
    }

    public ColumnModel Model { get; }

    public string Name => Model.Name;

    public ValueKind Kind { get; }

    /// <summary>The name, double quoted, checked against the name rule.</summary>
    public string Quoted { get; }

    public bool IsId => Model.System && Name == "id";

    public bool IsOwner => Model.System && Name == "owner_id";

    /// <summary><c>id</c>, <c>created_at</c> and <c>updated_at</c>: Orvano sets them, a request never does.</summary>
    public bool IsReadOnly => Model.System && Name is "id" or "created_at" or "updated_at";

    public bool IsRelation => !Model.System && Model.Type == ColumnType.Relation;

    public bool Required => Model.Required;
}

/// <summary>One table of a schema version: its columns in document order (system columns first), rules and indexes.</summary>
internal sealed class RowTable
{
    private readonly Dictionary<string, RowColumn> _byName;

    public RowTable(TableModel model)
    {
        Model = model;
        Name = model.Name;
        Quoted = SqlText.Quote(model.Name);
        Columns = [.. model.Columns.Where(c => c.System).Concat(model.Columns.Where(c => !c.System)).Select(c => new RowColumn(c))];
        _byName = Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
        Rules = model.Rules.ToPermissionRules();
        UniqueIndexes = model.Indexes.Where(i => i.Unique).ToDictionary(i => i.Name, i => i.Columns, StringComparer.Ordinal);
        Id = _byName["id"];
    }

    public TableModel Model { get; }

    public string Name { get; }

    public string Quoted { get; }

    public IReadOnlyList<RowColumn> Columns { get; }

    public RowColumn Id { get; }

    public PermissionRules Rules { get; }

    /// <summary>Each unique index's columns by the index name (a <c>23505</c> names the index).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> UniqueIndexes { get; }

    public RowColumn? Find(string name) => _byName.GetValueOrDefault(name);

    /// <summary>The column whose name is closest to <paramref name="name"/> within edit distance 2, or null.</summary>
    public string? Closest(string name) => Columns
        .Select(c => (c.Name, Distance: EditDistance(name, c.Name)))
        .Where(c => c.Distance <= 2)
        .OrderBy(c => c.Distance)
        .ThenBy(c => c.Name, StringComparer.Ordinal)
        .Select(c => c.Name)
        .FirstOrDefault();

    /// <summary>A hint naming the closest column, else listing the columns.</summary>
    public string HintFor(string name) => Closest(name) is { } closest
        ? $"Did you mean '{closest}'?"
        : "The columns of " + Name + " are: " + string.Join(", ", Columns.Take(30).Select(c => c.Name)) + (Columns.Count > 30 ? ", …" : ".");

    private static int EditDistance(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 2 || a.Length > 100)
        {
            return int.MaxValue;
        }

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}

/// <summary>One project's schema at one version, as the Rows API reads it. Immutable, so a cached copy is shared.</summary>
internal sealed class RowSchema
{
    private readonly Dictionary<string, RowTable> _tables;
    private readonly Dictionary<string, (string Table, string Column)> _foreignKeys;

    public RowSchema(int version, SchemaDocument document)
    {
        Version = version;
        _tables = document.Tables.ToDictionary(t => t.Name, t => new RowTable(t), StringComparer.Ordinal);
        _foreignKeys = new(StringComparer.Ordinal);
        foreach (var table in document.Tables)
        {
            foreach (var column in table.Columns.Where(c => c.Type == ColumnType.Relation))
            {
                _foreignKeys[SqlText.ForeignKeyName(table.Name, column.Name)] = (table.Name, column.Name);
            }
        }
    }

    public static RowSchema Empty { get; } = new(0, SchemaDocument.Empty);

    public int Version { get; }

    public int TableCount => _tables.Count;

    public RowTable? Find(string name) => _tables.GetValueOrDefault(name);

    /// <summary>The relation column a foreign key constraint belongs to (a <c>23503</c> names the constraint).</summary>
    public (string Table, string Column)? ForeignKey(string? constraint) =>
        constraint is not null && _foreignKeys.TryGetValue(constraint, out var found) ? found : null;
}
