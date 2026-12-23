using Orvano.Contracts;
using Orvano.Infrastructure.Permissions;

namespace Orvano.Modules.Realtime.Dispatch;

/// <summary>
/// One project's tables and buckets as realtime checks them (spec 0042, "Permission check" and "Storage channel"):
/// each table of every database (spec 0094, AC-18) with its parsed read rules and columns from <see cref="ISchemaOverview"/>, and each bucket's read rules from
/// <see cref="IBucketReadRules"/>, both read at one epoch of the project entry, so a migration and a bucket change share
/// one cache and one fail closed load. A read list that does not parse leaves its table or bucket closed to every caller
/// under rules.
/// </summary>
internal sealed class ProjectRules
{
    private ProjectRules(long epoch, IReadOnlyDictionary<string, TableRules> tables, IReadOnlyDictionary<string, BucketRules> buckets,
        IReadOnlyList<string> unparsable)
    {
        Epoch = epoch;
        Tables = tables;
        Buckets = buckets;
        Unparsable = unparsable;
    }

    /// <summary>The project entry's epoch when the schema was read.</summary>
    public long Epoch { get; }

    /// <summary>The tables of every database, by <c>{database}.{table}</c> (<see cref="Channels.ChannelKeys.TableKey"/>).</summary>
    public IReadOnlyDictionary<string, TableRules> Tables { get; }

    /// <summary>The buckets by name.</summary>
    public IReadOnlyDictionary<string, BucketRules> Buckets { get; }

    /// <summary>Tables (as <c>{database}.{table}</c>) and buckets (as <c>bucket name</c>) whose read list did not parse (logged once per load).</summary>
    public IReadOnlyList<string> Unparsable { get; }

    /// <summary>Reads the project's tables and buckets for <paramref name="epoch"/>.</summary>
    public static async Task<ProjectRules> LoadAsync(ISchemaOverview schemas, IBucketReadRules buckets, Orvano.Wire.Ids.ProjectId projectId, long epoch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schemas);
        ArgumentNullException.ThrowIfNull(buckets);
        var databases = await schemas.GetAsync(projectId, cancellationToken).ConfigureAwait(false);
        var bucketRules = await buckets.GetAsync(projectId, cancellationToken).ConfigureAwait(false);
        return From(databases, bucketRules, epoch);
    }

    public static ProjectRules From(IReadOnlyList<DatabaseSummary> databases, IReadOnlyList<BucketReadRule> buckets, long epoch)
    {
        ArgumentNullException.ThrowIfNull(databases);
        ArgumentNullException.ThrowIfNull(buckets);
        var tables = new Dictionary<string, TableRules>(StringComparer.Ordinal);
        var unparsable = new List<string>();
        foreach (var database in databases)
        {
            foreach (var table in database.Tables)
            {
                var key = Channels.ChannelKeys.TableKey(database.Name, table.Name);
                var rules = ParseRead(table.Read);
                if (rules is null)
                {
                    unparsable.Add(key);
                }

                tables[key] = new TableRules(table.Name, rules, table.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal), database.Name);
            }
        }

        var bucketsByName = new Dictionary<string, BucketRules>(StringComparer.Ordinal);
        foreach (var bucket in buckets)
        {
            var rules = ParseRead(bucket.Read);
            if (rules is null)
            {
                unparsable.Add("bucket " + bucket.Name);
            }

            bucketsByName[bucket.Name] = new BucketRules(bucket.Name, rules);
        }

        return new ProjectRules(epoch, tables, bucketsByName, unparsable);
    }

    private static PermissionRules? ParseRead(IReadOnlyList<string> read)
    {
        try
        {
            return PermissionRules.Parse(read, [], [], []);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>
/// The events that change a project's tables or their rules, after which <see cref="ProjectRules"/> loads again and a
/// resume stops (spec 0042, spec 0046): an applied migration, and from spec 0094 (AC-18) a created or deleted database,
/// so a replay never crosses into a new database that reuses a dropped one's name.
/// </summary>
internal static class SchemaEvents
{
    public static IReadOnlyList<string> Types { get; } = [Wire.Events.MigrationApplied.Type, Wire.Events.DatabaseCreated.Type, Wire.Events.DatabaseDeleted.Type];
}

/// <summary>One table: its read rules (null when they did not parse), its columns and its database's name (spec 0094).</summary>
internal sealed record TableRules(string Name, PermissionRules? Rules, IReadOnlyDictionary<string, ColumnSummary> Fields, string Database)
{
    /// <summary>
    /// Whether the caller may subscribe: a bypass caller always; under rules, only one whose read rules could match some row,
    /// as for a bucket. Everyone else gets one answer, so a channel never confirms a table the REST list hides (spec 0101, AC-10).
    /// </summary>
    public bool OpenTo(PermissionCaller caller) => caller.Bypass || (Rules?.CanEver(caller, PermissionAction.Read) ?? false);

    /// <summary>Whether the caller may read a row with this owner. Unparsed rules refuse everyone under rules.</summary>
    public bool CanRead(PermissionCaller caller, Guid? owner) => caller.Bypass || (Rules?.CanRead(caller, owner) ?? false);
}

/// <summary>One bucket: its read rules (null when they did not parse).</summary>
internal sealed record BucketRules(string Name, PermissionRules? Rules)
{
    /// <summary>
    /// Whether the caller may subscribe: a bypass caller always; under rules, only when the read list can let it read some
    /// file (spec 0043, AC-16), so a guest gets the same "not found" for an owner only bucket as <c>file.list</c> gives it.
    /// </summary>
    public bool OpenTo(PermissionCaller caller) => caller.Bypass || (Rules?.CanEver(caller, PermissionAction.Read) ?? false);

    /// <summary>Whether the caller may read a file with this owner. Unparsed rules refuse everyone under rules.</summary>
    public bool CanRead(PermissionCaller caller, Guid? owner) => caller.Bypass || (Rules?.CanRead(caller, owner) ?? false);
}
