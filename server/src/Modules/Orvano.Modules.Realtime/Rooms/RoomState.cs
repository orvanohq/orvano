using Orvano.Modules.Realtime.Connections;

namespace Orvano.Modules.Realtime.Rooms;

/// <summary>
/// One connection in one room's presence (spec 0044, AC-3): its opaque key, made at join and kept through updates, who
/// it is (from its credential, never from its state), and its state as the received UTF-8 text. Held only in memory,
/// by the project entry, under its gate.
/// </summary>
internal sealed class PresenceMember(RealtimeConnection connection, string key, string callerType, Orvano.Wire.Ids.UserId? userId, byte[] state)
{
    public RealtimeConnection Connection { get; } = connection;

    public string Key { get; } = key;

    /// <summary><c>user</c>, <c>guest</c>, <c>api_key</c> or <c>agent</c>.</summary>
    public string CallerType { get; } = callerType;

    public Orvano.Wire.Ids.UserId? UserId { get; } = userId;

    public byte[] State { get; set; } = state;

    /// <summary>A new key: 16 random bytes, base64url.</summary>
    public static string NewKey() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// One project's rooms in this process (spec 0044, "Data model"): presence members by room then connection, and the
/// frame budget. Every member is changed and every fan out runs under the project entry's gate, so all subscribers of a
/// room see one order of presence changes. Nothing here is ever written anywhere.
/// </summary>
internal sealed class RoomState
{
    private readonly Dictionary<string, Dictionary<RealtimeConnection, PresenceMember>> _members = new(StringComparer.Ordinal);
    private double _tokens = double.NaN;
    private long _refilledAt;
    private int _memberCount;

    /// <summary>Members on this process, for the gauge (read without the gate).</summary>
    public int MemberCount => Volatile.Read(ref _memberCount);

    /// <summary>The room's members (under the gate).</summary>
    public IReadOnlyCollection<PresenceMember> MembersOf(string room) =>
        _members.TryGetValue(room, out var members) ? members.Values : [];

    /// <summary>The connection's member in the room, or null (under the gate).</summary>
    public PresenceMember? Find(string room, RealtimeConnection connection) =>
        _members.TryGetValue(room, out var members) && members.TryGetValue(connection, out var member) ? member : null;

    /// <summary>Adds a member (under the gate).</summary>
    public void Add(string room, PresenceMember member)
    {
        if (!_members.TryGetValue(room, out var members))
        {
            members = [];
            _members[room] = members;
        }

        members[member.Connection] = member;
        Interlocked.Increment(ref _memberCount);
    }

    /// <summary>Removes the connection's member of the room and answers it, or null (under the gate).</summary>
    public PresenceMember? Remove(string room, RealtimeConnection connection)
    {
        if (!_members.TryGetValue(room, out var members) || !members.Remove(connection, out var member))
        {
            return null;
        }

        if (members.Count == 0)
        {
            _members.Remove(room);
        }

        Interlocked.Decrement(ref _memberCount);
        return member;
    }

    /// <summary>Every room the connection is a member of (under the gate).</summary>
    public IReadOnlyList<string> RoomsOf(RealtimeConnection connection) =>
        [.. _members.Where(pair => pair.Value.ContainsKey(connection)).Select(pair => pair.Key)];

    /// <summary>
    /// Takes <paramref name="frames"/> from the project's token bucket of <paramref name="perSecond"/> frames, refilled
    /// continuously; answers false and takes nothing when they do not fit (under the gate).
    /// </summary>
    public bool TryTakeFrames(int frames, int perSecond, TimeProvider time)
    {
        var now = time.GetTimestamp();
        if (double.IsNaN(_tokens))
        {
            _tokens = perSecond;
        }
        else
        {
            var elapsed = time.GetElapsedTime(_refilledAt, now).TotalSeconds;
            _tokens = Math.Min(perSecond, _tokens + (elapsed * perSecond));
        }

        _refilledAt = now;
        if (frames > _tokens)
        {
            return false;
        }

        _tokens -= frames;
        return true;
    }
}
