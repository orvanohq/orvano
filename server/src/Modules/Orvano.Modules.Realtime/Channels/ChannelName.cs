using System.Text.RegularExpressions;

namespace Orvano.Modules.Realtime.Channels;

/// <summary>The kinds of channel (spec 0042, "Channels").</summary>
internal enum ChannelKind
{
    /// <summary><c>db.{database}.{table}</c> (spec 0094).</summary>
    Table,

    /// <summary><c>db.{database}.{table}.{row id}</c> (spec 0094).</summary>
    Row,

    /// <summary><c>storage.{bucket}</c>.</summary>
    Storage,

    /// <summary><c>account</c>.</summary>
    Account,

    /// <summary><c>presence.{room}</c> (spec 0044).</summary>
    Presence,

    /// <summary><c>broadcast.{room}</c> (spec 0044).</summary>
    Broadcast,
}

/// <summary>A parsed channel name.</summary>
/// <param name="Kind">The kind.</param>
/// <param name="Table">The table, for db channels.</param>
/// <param name="Database">The database's name, for db channels (spec 0094).</param>
/// <param name="RowId">The row's ID, for a row channel.</param>
/// <param name="Bucket">The bucket, for a storage channel.</param>
/// <param name="Room">The room, for a presence or broadcast channel.</param>
internal sealed partial record ChannelName(ChannelKind Kind, string? Table, Guid? RowId, string? Bucket, Rooms.RoomName? Room = null, string? Database = null)
{
    /// <summary>The key a db channel's table has in <see cref="Dispatch.ProjectRules.Tables"/>: <c>{database}.{table}</c>.</summary>
    public string? TableKey => Table is null ? null : ChannelKeys.TableKey(Database!, Table);

    /// <summary>Whether this is a presence or broadcast channel.</summary>
    public bool IsRoom => Kind is ChannelKind.Presence or ChannelKind.Broadcast;

    /// <summary>The metric tag of the kind: <c>db</c>, <c>db_row</c>, <c>storage</c>, <c>account</c>, <c>presence</c> or <c>broadcast</c>.</summary>
    public string MetricName => Kind switch
    {
        ChannelKind.Table => "db",
        ChannelKind.Row => "db_row",
        ChannelKind.Storage => "storage",
        ChannelKind.Account => "account",
        ChannelKind.Presence => "presence",
        _ => "broadcast",
    };

    /// <summary>Parses a channel, or answers <see langword="null"/> when it breaks the grammar.</summary>
    public static ChannelName? TryParse(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 200)
        {
            return null;
        }

        if (text == "account")
        {
            return new ChannelName(ChannelKind.Account, null, null, null);
        }

        if (text.StartsWith("presence.", StringComparison.Ordinal))
        {
            return Rooms.RoomName.TryParse(text["presence.".Length..]) is { } room ? new ChannelName(ChannelKind.Presence, null, null, null, room) : null;
        }

        if (text.StartsWith("broadcast.", StringComparison.Ordinal))
        {
            return Rooms.RoomName.TryParse(text["broadcast.".Length..]) is { } room ? new ChannelName(ChannelKind.Broadcast, null, null, null, room) : null;
        }

        if (text.StartsWith("storage.", StringComparison.Ordinal))
        {
            var bucket = text["storage.".Length..];
            return BucketGrammar().IsMatch(bucket) ? new ChannelName(ChannelKind.Storage, null, null, bucket) : null;
        }

        if (!text.StartsWith("db.", StringComparison.Ordinal))
        {
            return null;
        }

        // Spec 0094, AC-18: db.{database}.{table} and db.{database}.{table}.{row id}. The old db.{table} and
        // db.{table}.{row id} have one part fewer and break the grammar; they are never read as a database and a table.
        var parts = text["db.".Length..].Split('.');
        if (parts.Length is < 2 or > 3 || !DatabaseGrammar().IsMatch(parts[0]) || !TableGrammar().IsMatch(parts[1]))
        {
            return null;
        }

        if (parts.Length == 2)
        {
            return new ChannelName(ChannelKind.Table, parts[1], null, null, Database: parts[0]);
        }

        return RowGrammar().IsMatch(parts[2]) && Guid.TryParseExact(parts[2], "D", out var rowId)
            ? new ChannelName(ChannelKind.Row, parts[1], rowId, null, Database: parts[0])
            : null;
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{0,62}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TableGrammar();

    // Spec 0094's database name grammar (AC-2).
    [GeneratedRegex("^[a-z][a-z0-9_]{0,31}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DatabaseGrammar();

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex RowGrammar();

    // Spec 0041's bucket grammar.
    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,62}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex BucketGrammar();
}

/// <summary>The keys of the subscription index (spec 0042, "Data model").</summary>
internal static class ChannelKeys
{
    /// <summary>A table's key in a project's rules and in an event's resource: <c>{database}.{table}</c> (spec 0094).</summary>
    public static string TableKey(string database, string table) => database + "." + table;

    /// <summary>A table channel's key, from its <see cref="TableKey"/>.</summary>
    public static string Table(string tableKey) => "db:" + tableKey;

    /// <summary>A row channel's key, from its table's <see cref="TableKey"/>.</summary>
    public static string Row(string tableKey, Guid rowId) => "db:" + tableKey + ":" + rowId.ToString("D");

    public static string Storage(string bucket) => "storage:" + bucket;

    public static string Account(Guid userId) => "account:" + userId.ToString("N");

    /// <summary>A room channel's key: <c>presence:&lt;room&gt;</c> or <c>broadcast:&lt;room&gt;</c>.</summary>
    public static string Room(ChannelKind kind, string room) => (kind == ChannelKind.Presence ? PresencePrefix : BroadcastPrefix) + room;

    public const string PresencePrefix = "presence:";

    public const string BroadcastPrefix = "broadcast:";
}
