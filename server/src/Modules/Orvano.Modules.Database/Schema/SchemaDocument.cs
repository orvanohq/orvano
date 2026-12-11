using System.Text.Json;
using System.Text.Json.Serialization;
using Orvano.Infrastructure.Permissions;

namespace Orvano.Modules.Database.Schema;

/// <summary>The type of a column (spec 0028, "Schema document"). <see cref="Uuid"/> is only ever a system column.</summary>
internal enum ColumnType
{
    /// <summary>Any text (<c>text</c>).</summary>
    Text,

    /// <summary>A 64 bit whole number (<c>bigint</c>).</summary>
    Integer,

    /// <summary>An exact decimal number (<c>numeric</c>).</summary>
    Decimal,

    /// <summary>True or false (<c>boolean</c>).</summary>
    Boolean,

    /// <summary>A point in time (<c>timestamptz</c>).</summary>
    Datetime,

    /// <summary>Any JSON value (<c>jsonb</c>).</summary>
    Json,

    /// <summary>One of a fixed list of values (<c>text</c> with a check).</summary>
    Enum,

    /// <summary>A stored file's ID (<c>uuid</c> with no foreign key), in the column's bucket (spec 0051).</summary>
    File,

    /// <summary>A row of another table (<c>uuid</c> with a foreign key to its <c>id</c>).</summary>
    Relation,

    /// <summary>A UUID: the system columns <c>id</c> and <c>owner_id</c> only.</summary>
    Uuid,
}

/// <summary>What happens to rows pointing at a row that is deleted.</summary>
internal enum OnDelete
{
    /// <summary>The delete is refused while rows point at it.</summary>
    Restrict,

    /// <summary>The rows pointing at it are deleted too.</summary>
    Cascade,

    /// <summary>The pointing column is cleared.</summary>
    SetNull,
}

/// <summary>What deleting a row does to the file a file column names (spec 0051).</summary>
internal enum OnRowDelete
{
    /// <summary>The file stays.</summary>
    Keep,

    /// <summary>The file is deleted by a Storage job, when the deleting caller may delete it.</summary>
    Delete,
}

/// <summary>One column of a table.</summary>
/// <param name="Name">The column name.</param>
/// <param name="Type">Its type.</param>
/// <param name="Required">Whether it refuses <c>null</c>.</param>
/// <param name="Default">Its default as JSON of its type (<c>"now"</c> for a datetime meaning the transaction time), or <see langword="null"/> for none.</param>
/// <param name="Values">An enum's allowed values, in order; <see langword="null"/> for other types.</param>
/// <param name="References">The table a relation points at; <see langword="null"/> for other types.</param>
/// <param name="OnDelete">What a relation does when the row it points at is deleted; <see langword="null"/> for other types.</param>
/// <param name="System">Whether Orvano made it (<c>id</c>, <c>created_at</c>, <c>updated_at</c>, <c>owner_id</c>).</param>
/// <param name="Bucket">The bucket a file column's values name (spec 0051); <see langword="null"/> for other types, and for a
/// file column made before spec 0051, whose values then resolve nowhere.</param>
/// <param name="OnRowDelete">What deleting a row does to a file column's file (spec 0051); <see langword="null"/> for other
/// types, and for a file column made before spec 0051, which keeps its files.</param>
internal sealed record ColumnModel(
    string Name,
    ColumnType Type,
    bool Required,
    JsonElement? Default,
    IReadOnlyList<string>? Values,
    string? References,
    OnDelete? OnDelete,
    bool System,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Bucket = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OnRowDelete? OnRowDelete = null)
{
    /// <summary>Whether deleting a row deletes this column's file (spec 0051).</summary>
    [JsonIgnore]
    public bool DeletesFileWithRow => Type == ColumnType.File && OnRowDelete == Schema.OnRowDelete.Delete;
}

/// <summary>One index of a table.</summary>
/// <param name="Name">The generated index name.</param>
/// <param name="Columns">Its columns, in order.</param>
/// <param name="Unique">Whether it refuses two rows with the same values.</param>
/// <param name="System">Whether Orvano made it for <c>owner_id</c> or a relation column; it goes only with that column.</param>
internal sealed record IndexModel(string Name, IReadOnlyList<string> Columns, bool Unique, bool System);

/// <summary>
/// A table's permission rules (spec 0030): who may read, create, update and delete its rows under rules. Each list is
/// normalized (no repeats, in the stored order) and may be empty, which allows nothing.
/// </summary>
internal sealed record TableRules
{
    /// <summary>Creates the rules. A list stored as null (never written, but read defensively) reads as empty.</summary>
    public TableRules(IReadOnlyList<string> read, IReadOnlyList<string> create, IReadOnlyList<string> update, IReadOnlyList<string> delete)
    {
        Read = read ?? [];
        Create = create ?? [];
        Update = update ?? [];
        Delete = delete ?? [];
    }

    /// <summary>No rule: nothing is allowed under rules.</summary>
    public static TableRules Empty { get; } = new([], [], [], []);

    /// <summary>Who may read rows.</summary>
    public IReadOnlyList<string> Read { get; init; }

    /// <summary>Who may create rows.</summary>
    public IReadOnlyList<string> Create { get; init; }

    /// <summary>Who may update rows (they must also read them).</summary>
    public IReadOnlyList<string> Update { get; init; }

    /// <summary>Who may delete rows (they must also read them).</summary>
    public IReadOnlyList<string> Delete { get; init; }

    /// <summary>The rules as the permission engine's model. Throws when a stored entry no longer parses (fail closed).</summary>
    public PermissionRules ToPermissionRules() => PermissionRules.Parse(Read, Create, Update, Delete);

    /// <summary>The stored form of <paramref name="rules"/>.</summary>
    public static TableRules From(PermissionRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return new([.. rules.Read.Select(p => p.ToString())], [.. rules.Create.Select(p => p.ToString())],
            [.. rules.Update.Select(p => p.ToString())], [.. rules.Delete.Select(p => p.ToString())]);
    }
}

/// <summary>One table of the project.</summary>
internal sealed record TableModel
{
    /// <summary>Creates a table entry. A document stored before spec 0030 has no <c>rules</c>, which reads as empty.</summary>
    /// <param name="name">The table name.</param>
    /// <param name="columns">Its columns, the four system ones first.</param>
    /// <param name="indexes">Its indexes, by name.</param>
    /// <param name="rules">Its permission rules.</param>
    public TableModel(string name, IReadOnlyList<ColumnModel> columns, IReadOnlyList<IndexModel> indexes, TableRules? rules = null)
    {
        Name = name;
        Columns = columns;
        Indexes = indexes;
        Rules = rules ?? TableRules.Empty;
    }

    /// <summary>The table name.</summary>
    public string Name { get; init; }

    /// <summary>Its columns, the four system ones first.</summary>
    public IReadOnlyList<ColumnModel> Columns { get; init; }

    /// <summary>Its indexes, by name.</summary>
    public IReadOnlyList<IndexModel> Indexes { get; init; }

    /// <summary>Its permission rules (spec 0030): four lists, each empty when nothing is allowed.</summary>
    public TableRules Rules { get; init; }
}

/// <summary>Every table of one project, as stored in <c>db_meta.schemas.document</c>.</summary>
/// <param name="Tables">The tables, by name.</param>
internal sealed record SchemaDocument(IReadOnlyList<TableModel> Tables)
{
    /// <summary>A project with no table yet.</summary>
    public static SchemaDocument Empty { get; } = new([]);

    /// <summary>How the document is stored: the API's own rules (snake case, enums as snake case strings).</summary>
    public static JsonSerializerOptions StorageOptions { get; } = CreateOptions();

    /// <summary>Finds a table by name, or <see langword="null"/>.</summary>
    public TableModel? Find(string name) => Tables.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));

    public string ToJson() => JsonSerializer.Serialize(this, StorageOptions);

    /// <summary>Reads a stored document; a file column stored before spec 0051 reads as <c>on_row_delete: keep</c> (AC-1).</summary>
    public static SchemaDocument FromJson(string json)
    {
        var document = JsonSerializer.Deserialize<SchemaDocument>(json, StorageOptions) ?? throw new JsonException("The stored schema document is null.");
        if (!document.Tables.Any(t => t.Columns.Any(c => c.Type == ColumnType.File && c.OnRowDelete is null)))
        {
            return document;
        }

        return new SchemaDocument([.. document.Tables.Select(t => t with
        {
            Columns = [.. t.Columns.Select(c => c.Type == ColumnType.File && c.OnRowDelete is null ? c with { OnRowDelete = Schema.OnRowDelete.Keep } : c)],
        })]);
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false));
        return options;
    }
}
