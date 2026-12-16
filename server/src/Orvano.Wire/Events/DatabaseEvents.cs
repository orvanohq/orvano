using System.Text.Json.Serialization;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The database events of spec 0094 ("API surface").

/// <summary>The payload of the <c>database.created</c> event.</summary>
/// <param name="DatabaseId">The new database.</param>
/// <param name="Name">Its name, unique in the project and fixed.</param>
/// <param name="DatabaseType">Its engine, <c>type</c> on the wire: <c>postgres</c>.</param>
public sealed record DatabaseCreated(DatabaseId DatabaseId, string Name, [property: JsonPropertyName("type")] string DatabaseType)
{
    /// <summary>The event type and audit action: <c>database.created</c>.</summary>
    public const string Type = "database.created";

    /// <summary>The event's definition, registered by the Database module.</summary>
    public static EventDefinition<DatabaseCreated> Definition { get; } = new(
        Type,
        "A database was created",
        "Sent when a database is created in a project: its schema exists, empty, and a migration can add its first tables.",
        OrvanoJsonContext.Default.DatabaseCreated);
}

/// <summary>The payload of the <c>database.deleted</c> event.</summary>
/// <param name="DatabaseId">The deleted database.</param>
/// <param name="Name">Its name, which a later database may take again.</param>
/// <param name="DatabaseType">Its engine, <c>type</c> on the wire: <c>postgres</c>.</param>
/// <param name="Tables">The tables it held, sorted; all of them were dropped with their rows.</param>
/// <param name="ApprovalId">The approval this delete ran for (spec 0061), or <see langword="null"/> (left out) for a direct delete.</param>
public sealed record DatabaseDeleted(
    DatabaseId DatabaseId,
    string Name,
    [property: JsonPropertyName("type")] string DatabaseType,
    IReadOnlyList<string> Tables,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ApprovalId? ApprovalId = null)
{
    /// <summary>The event type and audit action: <c>database.deleted</c>.</summary>
    public const string Type = "database.deleted";

    /// <summary>The event's definition, registered by the Database module.</summary>
    public static EventDefinition<DatabaseDeleted> Definition { get; } = new(
        Type,
        "A database was deleted",
        "Sent when a database is deleted with every table and row in it, its migrations and its SQL console login. Files its file columns named stay in their buckets.",
        OrvanoJsonContext.Default.DatabaseDeleted);
}

// The migration events of spec 0028 ("Events"). None holds SQL or a default value. Spec 0094 adds the database.

/// <summary>The payload of the <c>migration.planned</c> event.</summary>
/// <param name="MigrationId">The planned migration.</param>
/// <param name="BaseVersion">The database's schema version it was planned on.</param>
/// <param name="Destructive">Whether it drops a table or a column, so applying it needs <c>confirm</c>.</param>
/// <param name="OperationCount">How many operations it holds.</param>
/// <param name="DatabaseId">The database it changes (spec 0094, AC-14).</param>
/// <param name="Database">That database's name.</param>
public sealed record MigrationPlanned(MigrationId MigrationId, int BaseVersion, bool Destructive, int OperationCount, DatabaseId DatabaseId, string Database)
{
    /// <summary>The event type and audit action: <c>migration.planned</c>.</summary>
    public const string Type = "migration.planned";

    /// <summary>The event's definition, registered by the Database module.</summary>
    public static EventDefinition<MigrationPlanned> Definition { get; } = new(
        Type,
        "A schema migration was planned",
        "Sent when a developer plans a migration: Orvano checked the operations against the schema and stored the SQL, warnings and names to confirm. Nothing in the database changed yet.",
        OrvanoJsonContext.Default.MigrationPlanned);
}

/// <summary>The payload of the <c>migration.applied</c> event.</summary>
/// <param name="MigrationId">The applied migration.</param>
/// <param name="Version">The schema version it made.</param>
/// <param name="Tables">The table names it touched, old and new names of a rename, sorted.</param>
/// <param name="DatabaseId">The database it changed (spec 0094, AC-14).</param>
/// <param name="Database">That database's name.</param>
/// <param name="ApprovalId">The approval this apply ran for (spec 0061), or <see langword="null"/> (left out) for a direct apply.</param>
public sealed record MigrationApplied(
    MigrationId MigrationId,
    int Version,
    IReadOnlyList<string> Tables,
    DatabaseId DatabaseId,
    string Database,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ApprovalId? ApprovalId = null)
{
    /// <summary>The event type and audit action: <c>migration.applied</c>.</summary>
    public const string Type = "migration.applied";

    /// <summary>The event's definition, registered by the Database module.</summary>
    public static EventDefinition<MigrationApplied> Definition { get; } = new(
        Type,
        "A schema migration was applied",
        "Sent when a planned migration ran: the database's tables changed and its schema version moved up by one. Anything that caches the schema reads it again.",
        OrvanoJsonContext.Default.MigrationApplied);
}

/// <summary>The payload of the <c>migration.discarded</c> event.</summary>
/// <param name="MigrationId">The discarded migration.</param>
/// <param name="DatabaseId">The database it was planned for (spec 0094, AC-14).</param>
/// <param name="Database">That database's name.</param>
public sealed record MigrationDiscarded(MigrationId MigrationId, DatabaseId DatabaseId, string Database)
{
    /// <summary>The event type and audit action: <c>migration.discarded</c>.</summary>
    public const string Type = "migration.discarded";

    /// <summary>The event's definition, registered by the Database module.</summary>
    public static EventDefinition<MigrationDiscarded> Definition { get; } = new(
        Type,
        "A planned migration was discarded",
        "Sent when a developer throws away a planned or expired migration that was never applied.",
        OrvanoJsonContext.Default.MigrationDiscarded);
}

// The row events of spec 0032. Each names its database and table as its resource (spec 0094: <database>.<table>, topic
// db.<database>.<table>.<action>) and carries the row
// in the Rows API's wire format, every column, so a delivery needs no second read. Events live Events:Retention.

/// <summary>A row was created through the Rows API (spec 0032).</summary>
/// <param name="Table">The table's name.</param>
/// <param name="Row">The new row: every column, in the Rows API's wire format.</param>
/// <param name="Database">The database's name (spec 0094, AC-15).</param>
/// <param name="DatabaseId">The database's ID, which tells a database from a later one that reuses its name.</param>
public sealed record RowCreated(string Table, System.Text.Json.JsonElement Row, string Database, DatabaseId DatabaseId)
{
    /// <summary>The event type.</summary>
    public const string Type = "db.row.created";

    /// <summary>The definition, with the resource nouns <c>database.table</c> (spec 0094).</summary>
    public static EventDefinition<RowCreated> Definition { get; } = new(
        Type,
        "A row was created",
        "Sent when the Rows API creates a row, once per row of a bulk insert. row holds every column of the new row in the Rows API's wire format; the resource is the database's name and the table's, joined by a dot.",
        OrvanoJsonContext.Default.RowCreated,
        resource: "database.table");
}

/// <summary>A row was updated through the Rows API (spec 0032).</summary>
/// <param name="Table">The table's name.</param>
/// <param name="Row">The row after the change: every column, in the Rows API's wire format.</param>
/// <param name="Changed">The columns the request sent, sorted.</param>
/// <param name="OldOwnerId">The row's owner before the change, so a subscriber can tell a row leaving its view.</param>
/// <param name="Database">The database's name (spec 0094, AC-15).</param>
/// <param name="DatabaseId">The database's ID, which tells a database from a later one that reuses its name.</param>
public sealed record RowUpdated(string Table, System.Text.Json.JsonElement Row, IReadOnlyList<string> Changed, UserId? OldOwnerId, string Database, DatabaseId DatabaseId)
{
    /// <summary>The event type.</summary>
    public const string Type = "db.row.updated";

    /// <summary>The definition, with the resource nouns <c>database.table</c> (spec 0094).</summary>
    public static EventDefinition<RowUpdated> Definition { get; } = new(
        Type,
        "A row was updated",
        "Sent when the Rows API updates a row, even when no value changed. row holds every column after the change, changed the columns the request sent, and old_owner_id the owner before it; the resource is the database's name and the table's, joined by a dot.",
        OrvanoJsonContext.Default.RowUpdated,
        resource: "database.table");
}

/// <summary>A row was deleted through the Rows API (spec 0032).</summary>
/// <param name="Table">The table's name.</param>
/// <param name="Row">The deleted row: every column, in the Rows API's wire format.</param>
/// <param name="Database">The database's name (spec 0094, AC-15).</param>
/// <param name="DatabaseId">The database's ID, which tells a database from a later one that reuses its name.</param>
public sealed record RowDeleted(string Table, System.Text.Json.JsonElement Row, string Database, DatabaseId DatabaseId)
{
    /// <summary>The event type.</summary>
    public const string Type = "db.row.deleted";

    /// <summary>The definition, with the resource nouns <c>database.table</c> (spec 0094).</summary>
    public static EventDefinition<RowDeleted> Definition { get; } = new(
        Type,
        "A row was deleted",
        "Sent when the Rows API deletes a row. Rows a cascade deletes or sets to null send no event. row holds every column of the deleted row; the resource is the database's name and the table's, joined by a dot.",
        OrvanoJsonContext.Default.RowDeleted,
        resource: "database.table");
}
