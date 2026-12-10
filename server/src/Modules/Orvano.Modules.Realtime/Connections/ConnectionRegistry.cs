using System.Collections.Immutable;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Options;
using Orvano.Modules.Realtime.Channels;
using Orvano.Modules.Realtime.Dispatch;
using Orvano.Modules.Realtime.Rooms;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Realtime.Connections;

/// <summary>A subscription as the index holds it: the connection and its subscription.</summary>
internal sealed record SubscriptionRef(RealtimeConnection Connection, Subscription Subscription);

/// <summary>One subscription of a connection.</summary>
/// <param name="Id">The client's ID.</param>
/// <param name="Channel">The channel as the client sent it.</param>
/// <param name="Name">The parsed channel.</param>
/// <param name="Key">Its index key.</param>
/// <param name="Filter">The filter, on a table channel.</param>
internal sealed record Subscription(string Id, string Channel, ChannelName Name, string Key, RowFilter? Filter);

/// <summary>
/// One project's live state in this process (spec 0042, "Data model"): its connections, the subscription index, the
/// epoch the dispatcher raises on every rules or bucket change, and the rules cache. Writers hold <see cref="Gate"/>;
/// the dispatcher reads the immutable snapshots without it. Lock order: a project entry's gate, then a connection's.
/// </summary>
internal sealed class ProjectEntry(ProjectId id)
{
    private volatile RealtimeConnection[] _connections = [];
    private volatile ImmutableDictionary<string, ImmutableArray<SubscriptionRef>> _index = ImmutableDictionary<string, ImmutableArray<SubscriptionRef>>.Empty.WithComparers(StringComparer.Ordinal);
    private volatile ProjectRules? _rules;
    private volatile RoomRuleSet? _roomRules;

    public ProjectId Id { get; } = id;

    /// <summary>The project's rooms in this process (spec 0044): presence members and the frame budget, under <see cref="Gate"/>.</summary>
    public RoomState Rooms { get; } = new();

    /// <summary>Raised under <see cref="Gate"/> by the dispatcher on every <c>room_rule.*</c> event (spec 0044).</summary>
    public long RoomEpoch { get; private set; }

    /// <summary>The project's room rules, or null until loaded (spec 0044, "Room rules").</summary>
    public RoomRuleSet? RoomRules => _roomRules;

    public object Gate { get; } = new();

    /// <summary>Raised under <see cref="Gate"/> by the dispatcher on every <c>migration.applied</c> and bucket event.</summary>
    public long Epoch { get; private set; }

    public ImmutableArray<RealtimeConnection> Connections => ImmutableCollectionsMarshal.AsImmutableArray(_connections);

    public ImmutableDictionary<string, ImmutableArray<SubscriptionRef>> Index => _index;

    public ProjectRules? Rules => _rules;

    public int ReadyCount { get; set; }

    public void Add(RealtimeConnection connection) => _connections = [.. _connections, connection];

    public void Remove(RealtimeConnection connection)
    {
        _connections = [.. _connections.Where(c => c != connection)];
        var index = _index;
        foreach (var (key, refs) in _index)
        {
            var kept = refs.RemoveAll(r => r.Connection == connection);
            if (kept.Length != refs.Length)
            {
                index = kept.IsEmpty ? index.Remove(key) : index.SetItem(key, kept);
            }
        }

        _index = index;
    }

    public void AddSubscription(RealtimeConnection connection, Subscription subscription)
    {
        var refs = _index.TryGetValue(subscription.Key, out var existing) ? existing : [];
        _index = _index.SetItem(subscription.Key, refs.Add(new SubscriptionRef(connection, subscription)));
    }

    public void RemoveSubscription(RealtimeConnection connection, Subscription subscription)
    {
        if (!_index.TryGetValue(subscription.Key, out var refs))
        {
            return;
        }

        var kept = refs.RemoveAll(r => r.Connection == connection && r.Subscription == subscription);
        _index = kept.IsEmpty ? _index.Remove(subscription.Key) : _index.SetItem(subscription.Key, kept);
    }

    /// <summary>Raises the epoch and drops the rules: called under <see cref="Gate"/> by the dispatcher.</summary>
    public void Bump()
    {
        Epoch++;
        _rules = null;
    }

    /// <summary>Installs rules read at <see cref="ProjectRules.Epoch"/>, only when no change has passed since (called under <see cref="Gate"/>).</summary>
    public bool TrySetRules(ProjectRules rules)
    {
        if (rules.Epoch != Epoch)
        {
            return false;
        }

        _rules = rules;
        return true;
    }

    public void DropRules()
    {
        _rules = null;
        _roomRules = null;
    }

    /// <summary>Raises the room epoch and drops the room rules: called under <see cref="Gate"/> by the dispatcher.</summary>
    public void BumpRooms()
    {
        RoomEpoch++;
        _roomRules = null;
    }

    /// <summary>Installs room rules read at <see cref="RoomRuleSet.Epoch"/>, only when no room rule change has passed since (under <see cref="Gate"/>).</summary>
    public bool TrySetRoomRules(RoomRuleSet rules)
    {
        if (rules.Epoch != RoomEpoch)
        {
            return false;
        }

        _roomRules = rules;
        return true;
    }

    /// <summary>The live subscriptions of one room channel, by its index key.</summary>
    public ImmutableArray<SubscriptionRef> SubscribersOf(string key) => _index.TryGetValue(key, out var refs) ? refs : [];
}

/// <summary>Why a slot was refused.</summary>
internal enum SlotRefusal
{
    None,
    Instance,
    Pending,
    Address,
    Project,
    Credential,
}

/// <summary>
/// Every connection of this process, by project, with the caps of spec 0042 AC-15: the instance, pending and address
/// caps from the upgrade on, the project and credential caps once signed in.
/// </summary>
internal sealed class ConnectionRegistry
{
    private readonly IOptions<RealtimeOptions> _options;

    private readonly object _gate = new();
    private readonly Dictionary<ProjectId, ProjectEntry> _projects = [];
    private readonly Dictionary<IPAddress, int> _perAddress = [];
    private readonly Dictionary<string, int> _perCredential = new(StringComparer.Ordinal);
    private readonly HashSet<RealtimeConnection> _all = [];
    private int _total;
    private int _pending;
    private volatile ProjectEntry[] _snapshot = [];
    private long _dispatched = -1;

    public ConnectionRegistry(IOptions<RealtimeOptions> options, RealtimeMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        _options = options;
        metrics.ObserveRooms(CountRooms);
    }

    // The room gauges (spec 0044, "Observability"): members, and rooms with a subscriber, over every project entry.
    private (long Members, long Rooms) CountRooms()
    {
        long members = 0;
        long rooms = 0;
        foreach (var entry in Projects)
        {
            members += entry.Rooms.MemberCount;
            rooms += entry.Index.Keys
                .Where(k => k.StartsWith(ChannelKeys.PresencePrefix, StringComparison.Ordinal) || k.StartsWith(ChannelKeys.BroadcastPrefix, StringComparison.Ordinal))
                .Select(k => k[(k.IndexOf(':', StringComparison.Ordinal) + 1)..])
                .Distinct(StringComparer.Ordinal)
                .LongCount();
        }

        return (members, rooms);
    }

    /// <summary>Every project entry with connections, for the dispatcher.</summary>
    /// <summary>
    /// The position this process's dispatcher has fully handled (every event up to it was queued or held for its
    /// connections), or -1 before its first round and after a reset. A <c>pong</c>'s cursor reads it (spec 0046).
    /// </summary>
    public long DispatchedPosition
    {
        get => Volatile.Read(ref _dispatched);
        set => Volatile.Write(ref _dispatched, value);
    }

    public ImmutableArray<ProjectEntry> Projects => ImmutableCollectionsMarshal.AsImmutableArray(_snapshot);

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _total;
            }
        }
    }

    public ProjectEntry? Find(ProjectId projectId)
    {
        lock (_gate)
        {
            return _projects.GetValueOrDefault(projectId);
        }
    }

    /// <summary>Takes an upgrade slot against the instance, pending and address caps.</summary>
    public SlotRefusal TryOpen(RealtimeConnection connection)
    {
        var settings = _options.Value;
        var address = connection.ClientIp;
        lock (_gate)
        {
            if (_total >= settings.MaxConnections)
            {
                return SlotRefusal.Instance;
            }

            if (_pending >= settings.MaxPendingConnections)
            {
                return SlotRefusal.Pending;
            }

            if (address is not null && _perAddress.GetValueOrDefault(address) >= settings.MaxConnectionsPerAddress)
            {
                return SlotRefusal.Address;
            }

            _total++;
            _pending++;
            _all.Add(connection);
            if (address is not null)
            {
                _perAddress[address] = _perAddress.GetValueOrDefault(address) + 1;
            }

            return SlotRefusal.None;
        }
    }

    /// <summary>Puts a connection into its project's entry (state <c>checking</c>), creating the entry when needed.</summary>
    public ProjectEntry Join(RealtimeConnection connection)
    {
        lock (_gate)
        {
            if (!_projects.TryGetValue(connection.ProjectId, out var entry))
            {
                entry = new ProjectEntry(connection.ProjectId);
                _projects[connection.ProjectId] = entry;
                _snapshot = [.. _snapshot, entry];
            }

            lock (entry.Gate)
            {
                entry.Add(connection);
            }

            return entry;
        }
    }

    /// <summary>Moves a connection from pending to signed in, against the project and credential caps.</summary>
    public SlotRefusal TrySignIn(ProjectEntry entry, string? credentialKey)
    {
        var settings = _options.Value;
        lock (_gate)
        {
            if (entry.ReadyCount >= settings.MaxConnectionsPerProject)
            {
                return SlotRefusal.Project;
            }

            if (credentialKey is not null && _perCredential.GetValueOrDefault(credentialKey) >= settings.MaxConnectionsPerCredential)
            {
                return SlotRefusal.Credential;
            }

            entry.ReadyCount++;
            _pending--;
            if (credentialKey is not null)
            {
                _perCredential[credentialKey] = _perCredential.GetValueOrDefault(credentialKey) + 1;
            }

            return SlotRefusal.None;
        }
    }

    /// <summary>Frees every slot a connection holds and drops it from its project; the last one drops the entry and its caches.</summary>
    public void Leave(RealtimeConnection connection, ProjectEntry? entry, bool signedIn, string? credentialKey)
    {
        lock (_gate)
        {
            if (!_all.Remove(connection))
            {
                return;
            }

            _total--;
            if (signedIn)
            {
                if (entry is not null)
                {
                    entry.ReadyCount--;
                }

                if (credentialKey is not null && _perCredential.TryGetValue(credentialKey, out var count))
                {
                    if (count <= 1)
                    {
                        _perCredential.Remove(credentialKey);
                    }
                    else
                    {
                        _perCredential[credentialKey] = count - 1;
                    }
                }
            }
            else
            {
                _pending--;
            }

            if (connection.ClientIp is { } address && _perAddress.TryGetValue(address, out var perAddress))
            {
                if (perAddress <= 1)
                {
                    _perAddress.Remove(address);
                }
                else
                {
                    _perAddress[address] = perAddress - 1;
                }
            }

            if (entry is null)
            {
                return;
            }

            lock (entry.Gate)
            {
                entry.Remove(connection);
                if (entry.Connections.IsEmpty && _projects.TryGetValue(entry.Id, out var current) && current == entry)
                {
                    _projects.Remove(entry.Id);
                    entry.DropRules();
                    _snapshot = [.. _snapshot.Where(e => e != entry)];
                }
            }
        }
    }

    /// <summary>Every open connection, for a clean stop or a reset.</summary>
    public IReadOnlyList<RealtimeConnection> All()
    {
        lock (_gate)
        {
            return [.. _all];
        }
    }
}
