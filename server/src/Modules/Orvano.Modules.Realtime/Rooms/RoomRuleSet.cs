using Orvano.Infrastructure.Permissions;
using Orvano.Wire.Api;

namespace Orvano.Modules.Realtime.Rooms;

/// <summary>One stored room rule as read: its prefix and the two stored lists.</summary>
internal sealed record StoredRoomRule(string Prefix, IReadOnlyList<string> Join, IReadOnlyList<string> Send);

/// <summary>One parsed room rule. A list that did not parse is <see langword="null"/> and refuses every caller under rules.</summary>
internal sealed record ParsedRoomRule(string Prefix, IReadOnlyList<string> Segments, IReadOnlyList<Principal>? Join, IReadOnlyList<Principal>? Send);

/// <summary>
/// One project's room rules (spec 0044, "Room rules"), read at one room epoch of the project entry. For a room, the
/// rule whose prefix has the most matching leading segments wins, then <c>*</c>, then the built in default
/// (<c>users</c> for both actions). A bypass caller always passes; a key or agent also needs <c>realtime.write</c> to send.
/// </summary>
internal sealed class RoomRuleSet
{
    private static readonly IReadOnlyList<Principal> UsersOnly = [Parse("users")];

    private readonly Dictionary<string, ParsedRoomRule> _byPrefix;

    private RoomRuleSet(long epoch, Dictionary<string, ParsedRoomRule> byPrefix, IReadOnlyList<string> unparsable)
    {
        Epoch = epoch;
        _byPrefix = byPrefix;
        Unparsable = unparsable;
    }

    /// <summary>The built in rule: signed in users may join and send.</summary>
    public static ParsedRoomRule Default { get; } = new("", [], UsersOnly, UsersOnly);

    /// <summary>The project entry's room epoch when the rules were read.</summary>
    public long Epoch { get; }

    /// <summary>Prefixes whose stored lists did not parse (logged once per load, prefix only).</summary>
    public IReadOnlyList<string> Unparsable { get; }

    /// <summary>Builds the set from stored rows.</summary>
    public static RoomRuleSet From(IEnumerable<StoredRoomRule> rows, long epoch)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var byPrefix = new Dictionary<string, ParsedRoomRule>(StringComparer.Ordinal);
        var unparsable = new List<string>();
        foreach (var row in rows)
        {
            var join = TryParseAll(row.Join);
            var send = TryParseAll(row.Send);
            if (join is null || send is null)
            {
                unparsable.Add(row.Prefix);
            }

            var segments = row.Prefix == RoomName.Any ? [] : row.Prefix.Split('.');
            byPrefix[row.Prefix] = new ParsedRoomRule(row.Prefix, segments, join, send);
        }

        return new RoomRuleSet(epoch, byPrefix, unparsable);
    }

    /// <summary>The rule that governs <paramref name="room"/>.</summary>
    public ParsedRoomRule RuleFor(RoomName room)
    {
        ArgumentNullException.ThrowIfNull(room);
        var segments = room.Segments;
        for (var length = segments.Count; length >= 1; length--)
        {
            var prefix = length == segments.Count ? room.Text : string.Join('.', segments.Take(length));
            if (_byPrefix.TryGetValue(prefix, out var rule))
            {
                return rule;
            }
        }

        return _byPrefix.TryGetValue(RoomName.Any, out var any) ? any : Default;
    }

    /// <summary>Whether the caller may subscribe to the room's presence and broadcast channels.</summary>
    public bool CanJoin(PermissionCaller caller, RoomName room) => Allows(caller, room, RuleFor(room).Join);

    /// <summary>Whether the caller may track presence and broadcast in the room (the scope is checked apart).</summary>
    public bool CanSend(PermissionCaller caller, RoomName room) => Allows(caller, room, RuleFor(room).Send);

    /// <summary>
    /// The caller's own user when its canonical <c>usr_</c> text is one of the room's segments, so <c>owner</c> means
    /// "my own ID is a segment of this room".
    /// </summary>
    public static Guid? OwnerOf(PermissionCaller caller, RoomName room)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(room);
        if (caller.UserId is not { } user)
        {
            return null;
        }

        var text = Orvano.Wire.Ids.UserId.From(user).ToString();
        return room.Segments.Contains(text, StringComparer.Ordinal) ? user : null;
    }

    private static bool Allows(PermissionCaller caller, RoomName room, IReadOnlyList<Principal>? list)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (caller.Bypass)
        {
            return true;
        }

        if (list is null)
        {
            return false;
        }

        var owner = OwnerOf(caller, room);
        foreach (var principal in list)
        {
            if (principal.Matches(caller, owner))
            {
                return true;
            }
        }

        return false;
    }

    private static List<Principal>? TryParseAll(IReadOnlyList<string> texts)
    {
        var principals = new List<Principal>(texts.Count);
        foreach (var text in texts)
        {
            if (!Principal.TryParse(text, out var principal, out _))
            {
                return null;
            }

            principals.Add(principal);
        }

        return principals;
    }

    private static Principal Parse(string text) =>
        Principal.TryParse(text, out var principal, out var error) ? principal : throw new InvalidOperationException(error);

    /// <summary>The scope a key or agent needs to send (spec 0044, "Room rules").</summary>
    public const string SendScope = ApiScopes.RealtimeWrite;
}
