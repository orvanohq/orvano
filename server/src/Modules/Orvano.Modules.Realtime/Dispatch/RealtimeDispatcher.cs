using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Realtime.Channels;
using Orvano.Modules.Realtime.Connections;
using Orvano.Modules.Realtime.Rooms;
using Orvano.Wire.Events;
using Orvano.Wire.Realtime;

namespace Orvano.Modules.Realtime.Dispatch;

/// <summary>
/// The one reader of the event log for realtime in this process (spec 0042, "Dispatcher", AC-17): follows the log from
/// the head, in position order, holding no bookmark, and hands each event to the connections of its project. It never
/// waits for a socket; it awaits the database only for the log reads and the bounded rules loads.
/// </summary>
internal sealed partial class RealtimeDispatcher(
    ConnectionRegistry registry,
    IEventLog log,
    IPipelineSignals signals,
    ISchemaOverview schemas,
    IBucketReadRules buckets,
    Persistence.RoomRuleStore roomRules,
    DatabaseReadiness readiness,
    EventDelivery delivery,
    IOptions<RealtimeOptions> options,
    IOptions<EventsOptions> events,
    RealtimeMetrics metrics,
    TimeProvider time,
    ILogger<RealtimeDispatcher> logger)
{
    private const int TailCheckEvery = 20;

    private static readonly string[] RoomRuleTypes = [RoomRuleCreated.Type, RoomRuleUpdated.Type, RoomRuleDeleted.Type];

    private static readonly string[] Types =
        [.. ControlEvents.Types, .. SchemaEvents.Types, .. BucketEvents.Types, .. RowEvents.Types, .. FileEvents.Types, .. AccountEvents.Types, .. RoomRuleTypes];

    private readonly EventDelivery _delivery = delivery;
    private long _position = -1;
    private long _seenHead;
    private int _rounds;
    private long? _failingSince;

    /// <summary>The position the dispatcher has handled up to, for tests and the lag gauge.</summary>
    public long Position => Volatile.Read(ref _position);

    // Written after a whole window; a pong reads it through the registry (spec 0046, "the pong's place").
    private void SetPosition(long position)
    {
        Volatile.Write(ref _position, position);
        registry.DispatchedPosition = position;
    }

    /// <summary>The loop: waits for the database, then dispatches until stopped. Run by <see cref="RealtimeDispatcherService"/>.</summary>
    public async Task RunAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                var seen = signals.Generation(PipelineSignal.Events);
                var moved = await DispatchOnceAsync(stoppingToken).ConfigureAwait(false);
                if (!moved)
                {
                    await signals.WaitAsync(PipelineSignal.Events, seen, events.Value.PollInterval, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping: the service closes the connections.
        }
    }

    /// <summary>Closes every connection with <c>1001</c> on a clean stop (AC-18).</summary>
    public void CloseForStop()
    {
        foreach (var connection in registry.All())
        {
            connection.Close(RealtimeCloseCodes.Stopping, "server stopping", null);
        }
    }

    /// <summary>
    /// One round: reads one window of the log and dispatches it. Answers whether the position moved over events,
    /// so the loop reads again at once instead of waiting.
    /// </summary>
    internal async Task<bool> DispatchOnceAsync(CancellationToken cancellationToken)
    {
        long head;
        IReadOnlyList<RecordedEvent> window;
        long upTo;
        try
        {
            head = await log.GetHeadAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _seenHead, head);
            metrics.Lag(_position < 0 ? 0 : head - _position);
            if (_position < 0)
            {
                // Whoever joined before this head was read may have events below it that no round will read.
                if (!registry.Projects.IsEmpty)
                {
                    LogReset(logger, "connections joined before the dispatcher had its place in the log", _position, head);
                    Reset(head);
                    return false;
                }

                SetPosition(head);
                _failingSince = null;
                return false;
            }

            if (head < _position)
            {
                LogReset(logger, "the log head is below the dispatcher's position", _position, head);
                Reset(head);
                return false;
            }

            if (registry.Projects.IsEmpty)
            {
                SetPosition(head);
                _failingSince = null;
                return false;
            }

            if (head == _position)
            {
                _failingSince = null;
                return false;
            }

            // The first round with events checks too, then every few rounds.
            if (_rounds++ % TailCheckEvery == 0)
            {
                var tail = await log.GetTailAsync(cancellationToken).ConfigureAwait(false);
                if (tail > _position + 1)
                {
                    LogReset(logger, "the log was trimmed past the dispatcher's position", _position, head);
                    Reset(head);
                    return false;
                }
            }

            upTo = Math.Min(head, _position + options.Value.DispatchBatchSize);
            window = await log.ReadWindowAsync(_position, upTo, Types, cancellationToken).ConfigureAwait(false);
            _failingSince = null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogReadFailed(logger, exception);
            var now = time.GetTimestamp();
            _failingSince ??= now;
            if (time.GetElapsedTime(_failingSince.Value, now) >= options.Value.MaxDispatchOutage)
            {
                LogReset(logger, "the log could not be read for too long", _position, -1);
                CloseAll(RealtimeErrors.Restarting, "The server lost its event log for too long; connect again.");
                SetPosition(-1);
                _failingSince = null;
            }

            await Task.Delay(events.Value.PollInterval, time, cancellationToken).ConfigureAwait(false);
            return false;
        }

        foreach (var recorded in window)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                await DispatchAsync(recorded, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Fail closed: what the event changed is unknown, so its project's connections start over, and the stream goes on.
                LogDispatchFailed(logger, exception, recorded.Event.Type, recorded.Position, recorded.Event.ProjectId?.ToString());
                if (recorded.Event.ProjectId is { } projectId && registry.Find(projectId) is { } entry)
                {
                    foreach (var connection in entry.Connections)
                    {
                        connection.End(RealtimeErrors.Restarting, RealtimeCloseCodes.Restarting, "An event of the project could not be handled; connect again.");
                    }
                }
            }

            metrics.Dispatched(Stopwatch.GetElapsedTime(started));
        }

        SetPosition(upTo);
        return true;
    }

    private async Task DispatchAsync(RecordedEvent recorded, CancellationToken cancellationToken)
    {
        if (recorded.Event.ProjectId is not { } projectId || registry.Find(projectId) is not { } entry)
        {
            return;
        }

        var type = recorded.Event.Type;
        if (SchemaEvents.Types.Contains(type) || BucketEvents.Types.Contains(type))
        {
            await OnRulesChangedAsync(entry, recorded, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (RoomRuleTypes.Contains(type))
        {
            await OnRoomRulesChangedAsync(entry, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (AccountEvents.Types.Contains(type))
        {
            _delivery.DeliverAccount(entry, recorded);
        }

        if (ControlEvents.Types.Contains(type))
        {
            foreach (var connection in entry.Connections)
            {
                connection.OnControlEvent(recorded);
            }

            // Spec 0044, AC-10: new labels may take a room or the right to send in it away.
            if (type == UserUpdated.Type)
            {
                await OnLabelsChangedAsync(entry, recorded, cancellationToken).ConfigureAwait(false);
            }

            if (type == ProjectDeleted.Type)
            {
                lock (entry.Gate)
                {
                    entry.Bump();
                }
            }

            return;
        }

        if (RowEvents.Types.Contains(type) || FileEvents.Types.Contains(type))
        {
            var rules = entry.Rules ?? await LoadRulesAsync(entry, cancellationToken).ConfigureAwait(false);
            if (rules is null)
            {
                return;
            }

            if (FileEvents.Types.Contains(type))
            {
                _delivery.DeliverFile(entry, rules, recorded);
            }
            else
            {
                _delivery.DeliverRow(entry, rules, recorded);
            }
        }
    }

    // migration.applied or bucket.*: raise the epoch, drop the rules, load them again, then end the subscriptions whose
    // table or bucket went away, closed to their caller, or no longer fits their filter (AC-13, AC-14). bucket.deleted
    // ends its bucket's subscriptions at its place in the log, even when a bucket of the same name exists again by now.
    private async Task OnRulesChangedAsync(ProjectEntry entry, RecordedEvent recorded, CancellationToken cancellationToken)
    {
        lock (entry.Gate)
        {
            entry.Bump();
        }

        if (recorded.Event.Type == BucketDeleted.Type && BucketEvents.NameOf(recorded.Event.Payload) is { } deleted)
        {
            lock (entry.Gate)
            {
                foreach (var reference in entry.Index.TryGetValue(ChannelKeys.Storage(deleted), out var onBucket) ? onBucket : [])
                {
                    if (reference.Connection.Accepts(recorded.Position))
                    {
                        reference.Connection.EndSubscription(entry, reference.Subscription, RealtimeErrors.ChannelGone.Code);
                    }
                }
            }
        }

        var rules = await LoadRulesAsync(entry, cancellationToken).ConfigureAwait(false);
        if (rules is null)
        {
            return;
        }

        lock (entry.Gate)
        {
            foreach (var reference in entry.Index.Values.SelectMany(refs => refs))
            {
                var subscription = reference.Subscription;
                var caller = reference.Connection.Caller;
                if (caller is null)
                {
                    continue;
                }

                bool gone;
                if (subscription.Name.TableKey is { } table)
                {
                    gone = !rules.Tables.TryGetValue(table, out var tableRules)
                        || !tableRules.OpenTo(caller.Permission)
                        || (subscription.Filter is { } filter && !filter.FitsTable(tableRules.Fields));
                }
                else if (subscription.Name.Bucket is { } bucket)
                {
                    gone = !rules.Buckets.TryGetValue(bucket, out var bucketRules) || !bucketRules.OpenTo(caller.Permission);
                }
                else
                {
                    continue;
                }

                if (gone)
                {
                    reference.Connection.EndSubscription(entry, subscription, RealtimeErrors.ChannelGone.Code);
                }
            }
        }
    }

    // room_rule.*: raise the room epoch, drop the room rules, load them again, then check every room subscription and
    // member of the project (spec 0044, AC-10). A failed load closes the project's connections 4011 (fail closed).
    private async Task OnRoomRulesChangedAsync(ProjectEntry entry, CancellationToken cancellationToken)
    {
        long epoch;
        lock (entry.Gate)
        {
            entry.BumpRooms();
            epoch = entry.RoomEpoch;
        }

        var rules = await LoadRoomRulesAsync(entry, epoch, cancellationToken).ConfigureAwait(false);
        if (rules is null)
        {
            return;
        }

        lock (entry.Gate)
        {
            if (entry.TrySetRoomRules(rules))
            {
                RecheckRooms(entry, rules, null);
            }
        }
    }

    // user.updated: the user's connections already carry the new labels; check their room subscriptions and members.
    private async Task OnLabelsChangedAsync(ProjectEntry entry, RecordedEvent recorded, CancellationToken cancellationToken)
    {
        var updated = System.Text.Json.JsonSerializer.Deserialize(recorded.Event.Payload, Orvano.Wire.OrvanoJsonContext.Default.UserUpdated);
        if (updated is null)
        {
            return;
        }

        var user = updated.UserId;
        var holdsRooms = entry.Index
            .Where(pair => IsRoomKey(pair.Key))
            .SelectMany(pair => pair.Value)
            .Any(reference => reference.Connection.Caller?.UserId == user);
        if (!holdsRooms)
        {
            return;
        }

        RoomRuleSet? rules;
        long epoch;
        lock (entry.Gate)
        {
            rules = entry.RoomRules;
            epoch = entry.RoomEpoch;
        }

        if (rules is null)
        {
            rules = await LoadRoomRulesAsync(entry, epoch, cancellationToken).ConfigureAwait(false);
            if (rules is null)
            {
                return;
            }
        }

        lock (entry.Gate)
        {
            if (entry.RoomRules is null)
            {
                entry.TrySetRoomRules(rules);
            }

            RecheckRooms(entry, entry.RoomRules ?? rules, user);
        }
    }

    // Under the entry's gate: a subscription that can no longer join is ended with realtime.channel_forbidden (and its
    // member leaves); a member that can no longer send leaves and is told so (spec 0044, AC-10).
    private static void RecheckRooms(ProjectEntry entry, RoomRuleSet rules, Orvano.Wire.Ids.UserId? onlyUser)
    {
        foreach (var (key, references) in entry.Index)
        {
            if (!IsRoomKey(key))
            {
                continue;
            }

            foreach (var reference in references)
            {
                var connection = reference.Connection;
                var caller = connection.Caller;
                if (caller is null || (onlyUser is { } user && caller.UserId != user))
                {
                    continue;
                }

                var subscription = reference.Subscription;
                var room = subscription.Name.Room!;
                if (!rules.CanJoin(caller.Permission, room))
                {
                    connection.EndRoomSubscription(entry, subscription, RealtimeErrors.ChannelForbidden.Code);
                }
                else if (subscription.Name.Kind == ChannelKind.Presence && connection.IsMemberOf(entry, room.Text)
                    && (!caller.HasScope(RoomRuleSet.SendScope) || !rules.CanSend(caller.Permission, room)))
                {
                    connection.LoseSend(entry, subscription);
                }
            }
        }
    }

    private static bool IsRoomKey(string key) =>
        key.StartsWith(ChannelKeys.PresencePrefix, StringComparison.Ordinal) || key.StartsWith(ChannelKeys.BroadcastPrefix, StringComparison.Ordinal);

    // Reads the project's room rules with RulesLoadTimeout; on failure closes the project's connections with 4011.
    private async Task<RoomRuleSet?> LoadRoomRulesAsync(ProjectEntry entry, long epoch, CancellationToken cancellationToken)
    {
        try
        {
            return await RoomRuleLoader.LoadAsync(roomRules, entry.Id, epoch, options.Value.RulesLoadTimeout, logger, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogRoomRulesFailed(logger, exception, entry.Id.ToString());
            foreach (var connection in entry.Connections)
            {
                connection.End(RealtimeErrors.Restarting, RealtimeCloseCodes.Restarting, "The project's room rules could not be read; connect again.");
            }

            return null;
        }
    }

    // Reads the project's rules with RulesLoadTimeout and installs them; on failure closes the project's connections
    // with 4011 (fail closed) and answers null.
    private async Task<ProjectRules?> LoadRulesAsync(ProjectEntry entry, CancellationToken cancellationToken)
    {
        long epoch;
        lock (entry.Gate)
        {
            epoch = entry.Epoch;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.Value.RulesLoadTimeout);
            var rules = await ProjectRules.LoadAsync(schemas, buckets, entry.Id, epoch, timeout.Token).ConfigureAwait(false);
            foreach (var table in rules.Unparsable)
            {
                LogRulesUnparsable(logger, entry.Id.ToString(), table);
            }

            lock (entry.Gate)
            {
                entry.TrySetRules(rules);
            }

            return rules;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogRulesFailed(logger, exception, entry.Id.ToString());
            foreach (var connection in entry.Connections)
            {
                connection.End(RealtimeErrors.Restarting, RealtimeCloseCodes.Restarting, "The project's table and bucket rules could not be read; connect again.");
            }

            return null;
        }
    }

    private void Reset(long head)
    {
        CloseAll(RealtimeErrors.Restarting, "The server restarted its event stream; connect again.");
        SetPosition(head);
        _failingSince = null;
    }

    // Also drops every project's rules: a change among the events passed over is never read, and a socket that is slow to
    // leave keeps its project's entry for the next ones.
    private void CloseAll(Orvano.Wire.Errors.ErrorDefinition error, string message)
    {
        foreach (var entry in registry.Projects)
        {
            lock (entry.Gate)
            {
                entry.Bump();
                entry.BumpRooms();
            }
        }

        foreach (var connection in registry.All())
        {
            connection.End(error, RealtimeCloseCodes.Restarting, message);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Realtime restarts its event stream: {Reason} (position {Position}, head {Head}).")]
    private static partial void LogReset(ILogger logger, string reason, long position, long head);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Realtime could not read the event log.")]
    private static partial void LogReadFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Realtime could not handle the event of type {Type} at position {Position}; the connections of project {ProjectId} close and the stream goes on.")]
    private static partial void LogDispatchFailed(ILogger logger, Exception exception, string type, long position, string? projectId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Realtime could not read the table and bucket rules of project {ProjectId}; its connections close.")]
    private static partial void LogRulesFailed(ILogger logger, Exception exception, string projectId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Realtime could not read the room rules of project {ProjectId}; its connections close.")]
    private static partial void LogRoomRulesFailed(ILogger logger, Exception exception, string projectId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The read rules of {Table} in project {ProjectId} do not parse; realtime keeps it closed to callers under rules.")]
    private static partial void LogRulesUnparsable(ILogger logger, string projectId, string table);
}
