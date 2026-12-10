using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Orvano.Modules.Realtime.Channels;
using Orvano.Modules.Realtime.Protocol;
using Orvano.Modules.Realtime.Rooms;
using Orvano.Wire.Realtime;

namespace Orvano.Modules.Realtime.Connections;

// Presence and broadcast rooms (spec 0044). Lock order everywhere: the project entry's gate, then one connection's gate;
// never two connections' gates at once. Every room change and fan out runs under the entry's gate; queueing is the
// non blocking TryEnqueue, so the gate is never held across a socket write.
internal sealed partial class RealtimeConnection
{
    private const int RoomAttempts = 3;
    private static readonly byte[] NullPayload = "null"u8.ToArray();

    private readonly Queue<long> _roomWindow = new();
    private volatile bool _hadRooms;

    // ---------------------------------------------------------------- subscribe

    // AC-1, AC-2: the join check, one subscription per room channel, the room's subscriber cap, then sync for presence.
    private async Task SubscribeRoomAsync(string id, string channel, ChannelName name, ConnectionCaller caller)
    {
        var entry = _entry!;
        var room = name.Room!;
        var key = ChannelKeys.Room(name.Kind, room.Text);
        for (var attempt = 0; attempt < RoomAttempts; attempt++)
        {
            var rules = await EnsureRoomRulesAsync(id).ConfigureAwait(false);
            if (rules is null)
            {
                return;
            }

            if (!rules.CanJoin(caller.Permission, room))
            {
                TryEnqueue(ServerFrames.Error(RealtimeErrors.ChannelForbidden, "The room rules do not let this caller join this room.",
                    "Ask the project's developers about its room rules; with no rule, only signed in users may join.", id));
                return;
            }

            lock (entry.Gate)
            {
                if (!ReferenceEquals(entry.RoomRules, rules))
                {
                    continue;
                }

                string? existing;
                lock (Gate)
                {
                    if (_close is not null)
                    {
                        return;
                    }

                    existing = _subscriptions.Values.FirstOrDefault(s => s.Key == key)?.Id;
                }

                if (existing is not null)
                {
                    TryEnqueue(ServerFrames.Error(RealtimeErrors.SubscriptionExists, $"This connection already subscribes to {channel}.",
                        $"The existing subscription is {existing}.", id));
                    return;
                }

                if (entry.SubscribersOf(key).Length >= Options.MaxRoomSubscribers)
                {
                    TryEnqueue(ServerFrames.Error(RealtimeErrors.RoomFull, $"This room channel already holds {Options.MaxRoomSubscribers} subscriptions on this server.", id: id));
                    return;
                }

                // The sync lists members of connections that are not closing; built before this connection's gate.
                byte[]? sync = null;
                if (name.Kind == ChannelKind.Presence)
                {
                    var members = entry.Rooms.MembersOf(room.Text).Where(m => !m.Connection.IsClosing).ToList();
                    sync = RoomFrames.Presence(id, room.Text, RoomFrames.Sync, members, this);
                }

                var subscription = new Subscription(id, channel, name, key, null);
                lock (Gate)
                {
                    if (_close is not null || RefuseCount(id))
                    {
                        return;
                    }

                    _hadRooms = true;
                    _subscriptions[id] = subscription;
                    TryEnqueue(ServerFrames.Subscribed(id, channel));
                    if (sync is not null)
                    {
                        TryEnqueue(sync);
                    }

                    entry.AddSubscription(this, subscription);
                }
            }

            _services.Metrics.Subscribed(name.MetricName);
            return;
        }

        TryEnqueue(ServerFrames.Error(RealtimeErrors.Restarting, "The project's room rules kept changing while subscribing.", "Try again.", id));
    }

    // The project's room rules, loaded when the slot is empty (spec 0044, "Room rules", Loading). On a failed read the
    // message gets realtime.restarting with its id and the socket stays open.
    private async Task<RoomRuleSet?> EnsureRoomRulesAsync(string id)
    {
        var entry = _entry!;
        for (var attempt = 0; attempt < RoomAttempts; attempt++)
        {
            long epoch;
            lock (entry.Gate)
            {
                if (entry.RoomRules is { } current)
                {
                    return current;
                }

                epoch = entry.RoomEpoch;
            }

            RoomRuleSet rules;
            try
            {
                rules = await RoomRuleLoader.LoadAsync(_services.RoomRules, ProjectId, epoch, Options.RulesLoadTimeout, _services.Logger, _lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !_lifetime.IsCancellationRequested)
            {
                LogRoomRulesFailed(_services.Logger, exception, Id);
                TryEnqueue(ServerFrames.Error(RealtimeErrors.Restarting, "The project's room rules could not be read right now.", "Try again shortly.", id));
                return null;
            }

            lock (entry.Gate)
            {
                if (entry.TrySetRoomRules(rules))
                {
                    return rules;
                }
            }
        }

        TryEnqueue(ServerFrames.Error(RealtimeErrors.Restarting, "The project's room rules kept changing.", "Try again.", id));
        return null;
    }

    // ---------------------------------------------------------------- presence

    // AC-3, AC-6: checks in the spec's order, then track or update under the entry's gate.
    private async Task PresenceAsync(ClientMessage message)
    {
        if (RoomSubscriptionOf(message, ChannelKind.Presence) is not { } subscription)
        {
            Count("presence", "invalid");
            return;
        }

        var id = subscription.Id;
        var room = subscription.Name.Room!;
        if (message.Field("state") is not { } state)
        {
            Untrack(subscription);
            return;
        }

        if (state.ValueKind != JsonValueKind.Object)
        {
            Count("presence", "invalid");
            TryEnqueue(ServerFrames.Error(RealtimeErrors.MessageInvalid, "state must be a JSON object, or null to leave the room.", id: id, field: "state"));
            return;
        }

        var raw = JsonMarshal.GetRawUtf8Value(state);
        if (raw.Length > Options.MaxPresenceStateBytes)
        {
            Count("presence", "too_large");
            TryEnqueue(ServerFrames.Error(RealtimeErrors.PayloadTooLarge, $"The state is larger than {Options.MaxPresenceStateBytes} bytes.", id: id, field: "state"));
            return;
        }

        var bytes = raw.ToArray();
        for (var attempt = 0; attempt < RoomAttempts; attempt++)
        {
            var caller = Caller!;
            if (!caller.HasScope(RoomRuleSet.SendScope))
            {
                Count("presence", "forbidden");
                TryEnqueue(ServerFrames.Error(RealtimeErrors.SendForbidden, "This credential does not hold realtime.write.", $"Use a credential that holds {RoomRuleSet.SendScope}.", id));
                return;
            }

            var rules = await EnsureRoomRulesAsync(id).ConfigureAwait(false);
            if (rules is null)
            {
                return;
            }

            if (!rules.CanSend(caller.Permission, room))
            {
                Count("presence", "forbidden");
                TryEnqueue(ServerFrames.Error(RealtimeErrors.SendForbidden, "The room rules do not let this caller track presence in this room.", id: id));
                return;
            }

            var entry = _entry!;
            lock (entry.Gate)
            {
                if (!ReferenceEquals(entry.RoomRules, rules))
                {
                    continue;
                }

                if (!IsLive(subscription))
                {
                    return;
                }

                var member = entry.Rooms.Find(room.Text, this);
                if (member is null && entry.Rooms.MembersOf(room.Text).Count >= Options.MaxPresenceMembers)
                {
                    Count("presence", "full");
                    TryEnqueue(ServerFrames.Error(RealtimeErrors.RoomFull, $"This room already holds {Options.MaxPresenceMembers} members.", id: id));
                    return;
                }

                var recipients = entry.SubscribersOf(subscription.Key);
                if (!TryChargeRoom(entry, recipients.Length, id, "presence"))
                {
                    return;
                }

                string presenceEvent;
                if (member is null)
                {
                    member = new PresenceMember(this, PresenceMember.NewKey(), caller.KindName, caller.UserId, bytes);
                    entry.Rooms.Add(room.Text, member);
                    presenceEvent = RoomFrames.Join;
                }
                else
                {
                    member.State = bytes;
                    presenceEvent = RoomFrames.Update;
                }

                FanOutPresence(entry, room.Text, presenceEvent, member, recipients);
            }

            Count("presence", "sent");
            return;
        }

        TryEnqueue(ServerFrames.Error(RealtimeErrors.Restarting, "The project's room rules kept changing.", "Try again.", id));
    }

    // state null or left out: leaves the room. Needs no right and is never rate limited; not tracked does nothing.
    private void Untrack(Subscription subscription)
    {
        var entry = _entry!;
        lock (entry.Gate)
        {
            if (entry.Rooms.Remove(subscription.Name.Room!.Text, this) is { } member)
            {
                FanOutPresence(entry, member, subscription.Name.Room!.Text);
            }
        }

        Count("presence", "sent");
    }

    // ---------------------------------------------------------------- broadcast

    // AC-5, AC-6: to every other subscription of the room's broadcast channel on this process, never back to the sender.
    private async Task BroadcastAsync(ClientMessage message)
    {
        if (RoomSubscriptionOf(message, ChannelKind.Broadcast) is not { } subscription)
        {
            Count("broadcast", "invalid");
            return;
        }

        var id = subscription.Id;
        var room = subscription.Name.Room!;
        if (!message.TryGetString("event", out var broadcastEvent) || broadcastEvent is null || !EventName().IsMatch(broadcastEvent))
        {
            Count("broadcast", "invalid");
            TryEnqueue(ServerFrames.Error(RealtimeErrors.MessageInvalid, "event must be 1 to 64 letters, digits, _, ., : or -.", id: id, field: "event"));
            return;
        }

        var payload = message.Root.TryGetProperty("payload", out var sent) ? JsonMarshal.GetRawUtf8Value(sent).ToArray() : NullPayload;
        if (payload.Length > Options.MaxBroadcastBytes)
        {
            Count("broadcast", "too_large");
            TryEnqueue(ServerFrames.Error(RealtimeErrors.PayloadTooLarge, $"The payload is larger than {Options.MaxBroadcastBytes} bytes.", id: id, field: "payload"));
            return;
        }

        for (var attempt = 0; attempt < RoomAttempts; attempt++)
        {
            var caller = Caller!;
            if (!caller.HasScope(RoomRuleSet.SendScope))
            {
                Count("broadcast", "forbidden");
                TryEnqueue(ServerFrames.Error(RealtimeErrors.SendForbidden, "This credential does not hold realtime.write.", $"Use a credential that holds {RoomRuleSet.SendScope}.", id));
                return;
            }

            var rules = await EnsureRoomRulesAsync(id).ConfigureAwait(false);
            if (rules is null)
            {
                return;
            }

            if (!rules.CanSend(caller.Permission, room))
            {
                Count("broadcast", "forbidden");
                TryEnqueue(ServerFrames.Error(RealtimeErrors.SendForbidden, "The room rules do not let this caller broadcast in this room.", id: id));
                return;
            }

            var entry = _entry!;
            lock (entry.Gate)
            {
                if (!ReferenceEquals(entry.RoomRules, rules))
                {
                    continue;
                }

                if (!IsLive(subscription))
                {
                    return;
                }

                var recipients = entry.SubscribersOf(subscription.Key).RemoveAll(r => ReferenceEquals(r.Connection, this));
                if (!TryChargeRoom(entry, recipients.Length, id, "broadcast"))
                {
                    return;
                }

                var tail = RoomFrames.BroadcastTail(room.Text, broadcastEvent, payload, caller.KindName, caller.UserId);
                foreach (var recipient in recipients)
                {
                    if (recipient.Connection.TryEnqueue(RoomFrames.Broadcast(recipient.Subscription.Id, tail)))
                    {
                        _services.Metrics.RoomFrame("broadcast");
                    }
                }
            }

            Count("broadcast", "sent");
            return;
        }

        TryEnqueue(ServerFrames.Error(RealtimeErrors.Restarting, "The project's room rules kept changing.", "Try again.", id));
    }

    // ---------------------------------------------------------------- shared checks

    // The id names a subscription of this connection (subscription_not_found) of the right kind (message_invalid, id).
    private Subscription? RoomSubscriptionOf(ClientMessage message, ChannelKind kind)
    {
        if (!message.TryGetString("id", out var id) || id is null)
        {
            TryEnqueue(ServerFrames.Error(RealtimeErrors.MessageInvalid, "id must be the string id of a subscription.", field: "id"));
            return null;
        }

        Subscription? subscription;
        lock (Gate)
        {
            _subscriptions.TryGetValue(id, out subscription);
        }

        if (subscription is null)
        {
            TryEnqueue(ServerFrames.Error(RealtimeErrors.SubscriptionNotFound, $"This connection has no subscription {Shorten(id)}.", id: ClientMessage.IsSubscriptionId(id) ? id : null));
            return null;
        }

        if (subscription.Name.Kind != kind)
        {
            var wanted = kind == ChannelKind.Presence ? "presence.{room}" : "broadcast.{room}";
            TryEnqueue(ServerFrames.Error(RealtimeErrors.MessageInvalid, $"id must name a {wanted} subscription.", id: id, field: "id"));
            return null;
        }

        return subscription;
    }

    // Under the entry's gate: the per connection window, then the project's frame budget (charged per recipient). A
    // refusal drops the message, answers realtime.room_rate_limited and charges nothing.
    private bool TryChargeRoom(ProjectEntry entry, int recipients, string id, string kind)
    {
        var now = _services.Time.GetTimestamp();
        var window = TimeSpan.FromSeconds(RealtimeProtocol.WindowSeconds);
        while (_roomWindow.Count > 0 && _services.Time.GetElapsedTime(_roomWindow.Peek(), now) >= window)
        {
            _roomWindow.Dequeue();
        }

        if (_roomWindow.Count >= Options.MaxRoomSendsPerWindow)
        {
            Count(kind, "rate_limited");
            TryEnqueue(ServerFrames.Error(RealtimeErrors.RoomRateLimited,
                $"This connection sent {Options.MaxRoomSendsPerWindow} presence and broadcast messages in the last {RealtimeProtocol.WindowSeconds} seconds.", id: id));
            return false;
        }

        if (!entry.Rooms.TryTakeFrames(recipients, Options.MaxRoomFramesPerSecond, _services.Time))
        {
            Count(kind, "rate_limited");
            TryEnqueue(ServerFrames.Error(RealtimeErrors.RoomRateLimited, "The project's rooms on this server are sending too many frames right now.", id: id));
            return false;
        }

        _roomWindow.Enqueue(now);
        return true;
    }

    // Whether this connection is open and still holds the subscription (under the entry's gate).
    private bool IsLive(Subscription subscription)
    {
        lock (Gate)
        {
            return _close is null && _subscriptions.TryGetValue(subscription.Id, out var live) && ReferenceEquals(live, subscription);
        }
    }

    private void Count(string kind, string result) => _services.Metrics.RoomMessage(kind, result);

    // ---------------------------------------------------------------- fan out and removal

    // Under the entry's gate: one change to every presence subscriber of the room. A closing recipient queues nothing.
    private void FanOutPresence(ProjectEntry entry, string room, string presenceEvent, PresenceMember member, System.Collections.Immutable.ImmutableArray<SubscriptionRef> recipients)
    {
        foreach (var recipient in recipients)
        {
            if (recipient.Connection.TryEnqueue(RoomFrames.Presence(recipient.Subscription.Id, room, presenceEvent, [member], recipient.Connection)))
            {
                _services.Metrics.RoomFrame("presence");
            }
        }
    }

    // Under the entry's gate: a member left; leave goes to every remaining presence subscriber of the room.
    private void FanOutPresence(ProjectEntry entry, PresenceMember member, string room) =>
        FanOutPresence(entry, room, RoomFrames.Leave, member, entry.SubscribersOf(ChannelKeys.Room(ChannelKind.Presence, room)));

    /// <summary>
    /// Ends a room subscription because the rules or labels took the room away (AC-10), with its member. Call under the
    /// project entry's gate.
    /// </summary>
    public void EndRoomSubscription(ProjectEntry entry, Subscription subscription, string reason)
    {
        EndSubscription(entry, subscription, reason);
        if (subscription.Name.Kind == ChannelKind.Presence && entry.Rooms.Remove(subscription.Name.Room!.Text, this) is { } member)
        {
            FanOutPresence(entry, member, subscription.Name.Room!.Text);
        }
    }

    /// <summary>
    /// A tracked member that can still join but can no longer send leaves the room and is told why (AC-10); the
    /// subscription stays. Call under the project entry's gate.
    /// </summary>
    public void LoseSend(ProjectEntry entry, Subscription subscription)
    {
        if (entry.Rooms.Remove(subscription.Name.Room!.Text, this) is { } member)
        {
            FanOutPresence(entry, member, subscription.Name.Room!.Text);
            TryEnqueue(ServerFrames.Error(RealtimeErrors.SendForbidden, "A room rule or label change took away your right to send in this room, so you left its presence.", id: subscription.Id));
        }
    }

    /// <summary>Whether this connection holds a presence member in the room (under the entry's gate).</summary>
    public bool IsMemberOf(ProjectEntry entry, string room) => entry.Rooms.Find(room, this) is not null;

    // Under the entry's gate, after this connection's gate is released: an unsubscribed presence subscription's member leaves.
    private void LeaveRoomOf(ProjectEntry entry, Subscription subscription)
    {
        if (subscription.Name.Kind == ChannelKind.Presence && entry.Rooms.Remove(subscription.Name.Room!.Text, this) is { } member)
        {
            FanOutPresence(entry, member, subscription.Name.Room!.Text);
        }
    }

    /// <summary>
    /// Removes every presence member of this connection and tells the rooms (AC-4). Idempotent. Runs right after a close,
    /// outside every connection lock, and again from the teardown as a backstop.
    /// </summary>
    internal void LeaveRooms()
    {
        if (!_hadRooms || _entry is not { } entry)
        {
            return;
        }

        lock (entry.Gate)
        {
            foreach (var room in entry.Rooms.RoomsOf(this))
            {
                if (entry.Rooms.Remove(room, this) is { } member)
                {
                    FanOutPresence(entry, member, room);
                }
            }
        }
    }

    // Called by Close once the connection is marked closing: the cleanup runs on the thread pool, never under a gate.
    private void ScheduleRoomCleanup()
    {
        if (_hadRooms)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static connection => connection.LeaveRooms(), this, preferLocal: false);
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_.:-]{1,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex EventName();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Realtime connection {ConnectionId} could not read its project's room rules.")]
    private static partial void LogRoomRulesFailed(ILogger logger, Exception exception, Guid connectionId);
}
