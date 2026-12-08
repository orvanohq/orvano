using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The migration events of spec 0028 ("Events"). None holds SQL or a default value.

/// <summary>The payload of the <c>migration.planned</c> event.</summary>
/// <param name="MigrationId">The planned migration.</param>
/// <param name="BaseVersion">The schema version it was planned on.</param>
/// <param name="Destructive">Whether it drops a table or a column, so applying it needs <c>confirm</c>.</param>
/// <param name="OperationCount">How many operations it holds.</param>
public sealed record MigrationPlanned(MigrationId MigrationId, int BaseVersion, bool Destructive, int OperationCount)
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
public sealed record MigrationApplied(MigrationId MigrationId, int Version, IReadOnlyList<string> Tables)
{
    /// <summary>The event type and audit action: <c>migration.applied</c>.</summary>
    public const string Type = "migration.applied";

    /// <summary>The event's definition, registered by the Database module.</summary>
    public static EventDefinition<MigrationApplied> Definition { get; } = new(
        Type,
        "A schema migration was applied",
        "Sent when a planned migration ran: the project's tables changed and the schema version moved up by one. Anything that caches the schema reads it again.",
        OrvanoJsonContext.Default.MigrationApplied);
}

/// <summary>The payload of the <c>migration.discarded</c> event.</summary>
/// <param name="MigrationId">The discarded migration.</param>
public sealed record MigrationDiscarded(MigrationId MigrationId)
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
