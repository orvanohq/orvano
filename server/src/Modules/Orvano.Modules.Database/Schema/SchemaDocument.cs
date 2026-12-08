using System.Text.Json;
using System.Text.Json.Serialization;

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

    /// <summary>A stored file's ID (<c>uuid</c>, wired to Storage in M4).</summary>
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

/// <summary>One column of a table.</summary>
/// <param name="Name">The column name.</param>
/// <param name="Type">Its type.</param>
/// <param name="Required">Whether it refuses <c>null</c>.</param>
/// <param name="Default">Its default as JSON of its type (<c>"now"</c> for a datetime meaning the transaction time), or <see langword="null"/> for none.</param>
/// <param name="Values">An enum's allowed values, in order; <see langword="null"/> for other types.</param>
/// <param name="References">The table a relation points at; <see langword="null"/> for other types.</param>
/// <param name="OnDelete">What a relation does when the row it points at is deleted; <see langword="null"/> for other types.</param>
/// <param name="System">Whether Orvano made it (<c>id</c>, <c>created_at</c>, <c>updated_at</c>, <c>owner_id</c>).</param>
internal sealed record ColumnModel(
    string Name,
    ColumnType Type,
    bool Required,
    JsonElement? Default,
    IReadOnlyList<string>? Values,
    string? References,
    OnDelete? OnDelete,
    bool System);

/// <summary>One index of a table.</summary>
/// <param name="Name">The generated index name.</param>
/// <param name="Columns">Its columns, in order.</param>
/// <param name="Unique">Whether it refuses two rows with the same values.</param>
/// <param name="System">Whether Orvano made it for <c>owner_id</c> or a relation column; it goes only with that column.</param>
internal sealed record IndexModel(string Name, IReadOnlyList<string> Columns, bool Unique, bool System);

/// <summary>One table of the project.</summary>
/// <param name="Name">The table name.</param>
/// <param name="Columns">Its columns, the four system ones first.</param>
/// <param name="Indexes">Its indexes, by name.</param>
internal sealed record TableModel(string Name, IReadOnlyList<ColumnModel> Columns, IReadOnlyList<IndexModel> Indexes);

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

    public static SchemaDocument FromJson(string json) =>
        JsonSerializer.Deserialize<SchemaDocument>(json, StorageOptions) ?? throw new JsonException("The stored schema document is null.");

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
