using Orvano.Modules.Realtime.Channels;
using Orvano.Modules.Realtime.Dispatch;
using Orvano.Modules.Realtime.Protocol;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Realtime;

namespace Orvano.Modules.Realtime.Connections;

internal sealed partial class RealtimeConnection
{
    private const int SubscribeAttempts = 3;

    // spec 0042, AC-3 to AC-5, AC-10 and AC-14.
    private Task SubscribeAsync(ClientMessage message) => SubscribeEntryAsync(message.Root, allowRooms: true);

    // One subscription, from a subscribe message or a resume entry (spec 0046, AC-2): the same checks and codes.
    private async Task SubscribeEntryAsync(System.Text.Json.JsonElement message, bool allowRooms)
    {
        if (!ClientMessage.TryGetString(message, "id", out var id) || !ClientMessage.IsSubscriptionId(id))
        {
            TryEnqueue(ServerFrames.Error(RealtimeErrors.MessageInvalid, "id must be 1 to 64 letters, digits, underscores or hyphens."));
            return;
        }

        if (!ClientMessage.TryGetString(message, "channel", out var channel) || channel is null)
        {
            TryEnqueue(ServerFrames.Error(RealtimeErrors.MessageInvalid, "channel must be a string.", id: id));
            return;
        }

        if (RefuseCount(id))
        {
            return;
        }

        var name = ChannelName.TryParse(channel);
        if (name is null)
        {
            TryEnqueue(ServerFrames.Error(RealtimeErrors.ChannelInvalid, $"{Shorten(channel)} is not a channel.", id: id));
            return;
        }

        if (!allowRooms && name.Kind is ChannelKind.Presence or ChannelKind.Broadcast)
        {
            TryEnqueue(ServerFrames.Error(RealtimeErrors.MessageInvalid, "A resume takes no room channel; subscribe to it after resumed.", id: id, field: "channel"));
            return;
        }

        var filter = ClientMessage.Field(message, "filter");
        if (filter is not null && name.Kind != ChannelKind.Table)
        {
            TryEnqueue(ServerFrames.Error(RealtimeErrors.FilterInvalid, "Only a db.{database}.{table} channel takes a filter.", id: id));
            return;
        }

        var caller = Caller!;
        switch (name.Kind)
        {
            case ChannelKind.Account:
                if (caller.ActorType != ActorType.User || caller.UserId is not { } user)
                {
                    TryEnqueue(ServerFrames.Error(RealtimeErrors.ChannelForbidden, "The account channel is only for a signed in end user.", id: id));
                    return;
                }

                Install(new Subscription(id!, channel, name, ChannelKeys.Account(user.Value), null), null);
                return;
            case ChannelKind.Presence or ChannelKind.Broadcast:
                await SubscribeRoomAsync(id!, channel, name, caller).ConfigureAwait(false);
                return;
            case ChannelKind.Storage:
                if (!caller.HasScope(ApiScopes.StorageRead))
                {
                    TryEnqueue(ServerFrames.Error(RealtimeErrors.ChannelForbidden, "This credential does not hold storage.read.", $"Use a credential that holds {ApiScopes.StorageRead}.", id));
                    return;
                }

                await SubscribeWithRulesAsync(id!, channel, name, null, caller).ConfigureAwait(false);
                return;
            default:
                if (!caller.HasScope(ApiScopes.DatabaseRead))
                {
                    TryEnqueue(ServerFrames.Error(RealtimeErrors.ChannelForbidden, "This credential does not hold database.read.", $"Use a credential that holds {ApiScopes.DatabaseRead}.", id));
                    return;
                }

                await SubscribeWithRulesAsync(id!, channel, name, filter, caller).ConfigureAwait(false);
                return;
        }
    }

    // A table, row or bucket channel: checked against the project's rules read at one epoch (AC-4, AC-5, AC-14).
    private async Task SubscribeWithRulesAsync(string id, string channel, ChannelName name, System.Text.Json.JsonElement? filter, ConnectionCaller caller)
    {
        var entry = _entry!;
        for (var attempt = 0; attempt < SubscribeAttempts; attempt++)
        {
            long epoch;
            lock (entry.Gate)
            {
                epoch = entry.Epoch;
            }

            ProjectRules rules;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                timeout.CancelAfter(Options.RulesLoadTimeout);
                rules = await ProjectRules.LoadAsync(_services.Schemas, _services.Buckets, ProjectId, epoch, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !_lifetime.IsCancellationRequested)
            {
                LogSchemaFailed(_services.Logger, exception, Id);
                TryEnqueue(ServerFrames.Error(RealtimeErrors.Restarting, "The project's tables and buckets could not be read right now.", "Try again shortly.", id));
                return;
            }

            Subscription subscription;
            if (name.Kind == ChannelKind.Storage)
            {
                // A bucket closed to a rules caller answers like a missing one, as the file endpoints do.
                if (!rules.Buckets.TryGetValue(name.Bucket!, out var bucket) || !bucket.OpenTo(caller.Permission))
                {
                    TryEnqueue(ServerFrames.Error(RealtimeErrors.ChannelNotFound, $"The project has no bucket {name.Bucket} you may read.", id: id));
                    return;
                }

                subscription = new Subscription(id, channel, name, ChannelKeys.Storage(name.Bucket!), null);
            }
            else
            {
                // A database the project lacks answers like an unknown table (spec 0094, AC-18).
                if (!rules.Tables.TryGetValue(name.TableKey!, out var table) || !table.OpenTo(caller.Permission))
                {
                    TryEnqueue(ServerFrames.Error(RealtimeErrors.ChannelNotFound, $"The project has no table {name.Table} in database {name.Database} you may read.", id: id));
                    return;
                }

                RowFilter? rowFilter = null;
                if (filter is { } sent)
                {
                    rowFilter = RowFilter.TryRead(sent, table.Fields, out var field, out var problem);
                    if (rowFilter is null)
                    {
                        TryEnqueue(ServerFrames.Error(RealtimeErrors.FilterInvalid, problem ?? "The filter is not valid.", id: id, field: field));
                        return;
                    }
                }

                var key = name.Kind == ChannelKind.Row ? ChannelKeys.Row(name.TableKey!, name.RowId!.Value) : ChannelKeys.Table(name.TableKey!);
                subscription = new Subscription(id, channel, name, key, rowFilter);
            }

            if (Install(subscription, rules))
            {
                return;
            }
        }

        TryEnqueue(ServerFrames.Error(RealtimeErrors.Restarting, "The project's tables or buckets kept changing while subscribing.", "Try again.", id));
    }

    // Joins the index unless a rules change passed since the read (then the caller reads again). Answers true when done.
    private bool Install(Subscription subscription, ProjectRules? rules)
    {
        var entry = _entry!;
        lock (entry.Gate)
        {
            if (rules is not null && rules.Epoch != entry.Epoch)
            {
                return false;
            }

            if (rules is not null && entry.Rules is null)
            {
                entry.TrySetRules(rules);
            }

            lock (Gate)
            {
                if (_close is not null || RefuseCount(subscription.Id))
                {
                    return true;
                }

                // subscribed goes into the queue before the index can hand the dispatcher this subscription.
                _subscriptions[subscription.Id] = subscription;
                TryEnqueue(ServerFrames.Subscribed(subscription.Id, subscription.Channel));
                entry.AddSubscription(this, subscription);
            }
        }

        _services.Metrics.Subscribed(subscription.Name.MetricName);
        return true;
    }

    // Under the gate or not: refuses a repeated ID or one past the cap, with its error.
    private bool RefuseCount(string? id)
    {
        lock (Gate)
        {
            if (_subscriptions.ContainsKey(id!))
            {
                TryEnqueue(ServerFrames.Error(RealtimeErrors.SubscriptionExists, $"This connection already has the subscription {id}.", id: id));
                return true;
            }

            if (_subscriptions.Count >= Options.MaxSubscriptions)
            {
                TryEnqueue(ServerFrames.Error(RealtimeErrors.SubscriptionLimit, $"This connection already holds {Options.MaxSubscriptions} subscriptions.", id: id));
                return true;
            }

            return false;
        }
    }

    private void Unsubscribe(ClientMessage message)
    {
        if (!message.TryGetString("id", out var id) || id is null)
        {
            TryEnqueue(ServerFrames.Error(RealtimeErrors.MessageInvalid, "id must be a string."));
            return;
        }

        var entry = _entry!;
        Subscription? removed;
        lock (entry.Gate)
        {
            lock (Gate)
            {
                if (!_subscriptions.Remove(id, out removed))
                {
                    TryEnqueue(ServerFrames.Error(RealtimeErrors.SubscriptionNotFound, $"This connection has no subscription {Shorten(id)}.", id: ClientMessage.IsSubscriptionId(id) ? id : null));
                    return;
                }

                entry.RemoveSubscription(this, removed);
                TryEnqueue(ServerFrames.Unsubscribed(id, RealtimeProtocol.ReasonRequested));
            }

            // Spec 0044, AC-4: unsubscribing from a presence channel leaves its room.
            LeaveRoomOf(entry, removed);
        }

        _services.Metrics.Unsubscribed(removed.Name.MetricName);
    }

    private static string Shorten(string text) => text.Length <= 80 ? text : text[..80] + "...";

    [Microsoft.Extensions.Logging.LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "Realtime connection {ConnectionId} could not read its project's tables and buckets.")]
    private static partial void LogSchemaFailed(Microsoft.Extensions.Logging.ILogger logger, Exception exception, Guid connectionId);
}
