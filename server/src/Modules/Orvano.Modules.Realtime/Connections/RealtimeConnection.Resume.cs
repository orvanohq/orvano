using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orvano.Infrastructure.Events;
using Orvano.Modules.Realtime.Dispatch;
using Orvano.Modules.Realtime.Protocol;
using Orvano.Modules.Realtime.Resume;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Realtime;

namespace Orvano.Modules.Realtime.Connections;

/// <summary>Where a connection is with its one resume (spec 0046, "Data model").</summary>
internal enum ResumeState
{
    None,
    Replaying,
    Done,
}

// Spec 0046, "The resume flow": the resume message, the hold, the log pass and the flush.
internal sealed partial class RealtimeConnection
{
    private static readonly TimeSpan AheadTolerance = TimeSpan.FromMinutes(1);

    // The types one resume reads in its single log pass: the boundaries, the control events and the deliverable ones.
    private static readonly string[] ResumeTypes =
        [.. new HashSet<string>([.. SchemaEvents.Types, .. BucketEvents.Types, .. ControlEvents.Types, .. RowEvents.Types, .. FileEvents.Types, .. AccountEvents.Types], StringComparer.Ordinal)];

    private readonly List<HeldFrame> _hold = [];
    private ResumeState _resume;
    private long _holdBytes;

    /// <summary>A frame the dispatcher queued for this connection while it replayed.</summary>
    private readonly record struct HeldFrame(long Position, byte[] Frame, bool Unsubscribed);

    /// <summary>The outcome of the log pass: a reason when nothing is replayed, else the built frames.</summary>
    private readonly record struct ReplayResult(ErrorDefinition? Reason, List<(long Position, byte[] Frame)> Frames, long Epoch, ConnectionCaller? Caller);

    // Under the gate: a cursor for this connection at a place, issued now.
    private string CursorAt(long position) => ResumeCursor.Issue(_services.KeyedHash, _binding, position, _services.Time.GetUtcNow());

    // Under the gate: the place up to which this connection has been sent every event of its subscriptions (spec 0046,
    // "the pong's place"): the dispatcher's handled position, the join position and the cursor floor.
    private long Place() => Math.Max(Math.Max(_services.Registry.DispatchedPosition, _joinPosition), _cursorFloor);

    // Under the gate: keeps a frame back while the connection replays, under the send queue's caps (AC-9).
    private bool Hold(long position, byte[] frame, bool unsubscribed)
    {
        if (_hold.Count + 1 > Options.SendQueueMessages || _holdBytes + frame.Length > Options.SendQueueBytes)
        {
            Close(RealtimeCloseCodes.TooSlow, RealtimeErrors.TooSlow.Code, null, discard: true);
            return false;
        }

        _hold.Add(new HeldFrame(position, frame, unsubscribed));
        _holdBytes += frame.Length;
        return true;
    }

    private async Task ResumeAsync(ClientMessage message)
    {
        // 1. Shape: refused before anything is subscribed; the connection may still resume later.
        lock (Gate)
        {
            if (_resume != ResumeState.None || _subscriptions.Count > 0)
            {
                TryEnqueue(ServerFrames.Error(RealtimeErrors.MessageInvalid, _resume != ResumeState.None
                    ? "This connection already resumed."
                    : "A resume must come before any subscribe.", field: "type"));
                return;
            }
        }

        if (!message.TryGetString("cursor", out var cursor) || cursor is null || cursor.Length > ResumeCursor.MaxLength)
        {
            TryEnqueue(ServerFrames.Error(RealtimeErrors.MessageInvalid, $"cursor must be a string of at most {ResumeCursor.MaxLength} characters.", field: "cursor"));
            return;
        }

        if (message.Field("subscriptions") is not { ValueKind: JsonValueKind.Array } entries
            || entries.GetArrayLength() is var count && (count < 1 || count > Options.MaxSubscriptions)
            || entries.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.Object))
        {
            TryEnqueue(ServerFrames.Error(RealtimeErrors.MessageInvalid, $"subscriptions must be an array of 1 to {Options.MaxSubscriptions} objects.", field: "subscriptions"));
            return;
        }

        var started = Stopwatch.GetTimestamp();

        // 2. The tag and the issue time, on the CPU only; the outcome waits until R is read. 3. Hold on.
        byte[] binding;
        lock (Gate)
        {
            if (_close is not null)
            {
                return;
            }

            binding = _binding;
            _resume = ResumeState.Replaying;
            _hold.Clear();
            _holdBytes = 0;
        }

        ErrorDefinition? reason = null;
        var now = _services.Time.GetUtcNow();
        if (!ResumeCursor.TryRead(_services.KeyedHash, binding, cursor, out var point) || point.IssuedAt - now > AheadTolerance)
        {
            reason = RealtimeErrors.ResumeInvalid;
        }
        else if (now - point.IssuedAt > Options.ResumeWindow)
        {
            reason = RealtimeErrors.ResumeExpired;
        }

        long? head = null;
        var result = new ReplayResult(null, [], 0, null);
        var slot = false;
        try
        {
            // 4. Install every entry through the subscribe path, answers straight to the send queue.
            foreach (var entry in entries.EnumerateArray())
            {
                if (IsClosing)
                {
                    return;
                }

                await SubscribeEntryAsync(entry, allowRooms: false).ConfigureAwait(false);
            }

            // 5. R, then the checks that need the log, then a slot.
            try
            {
                head = await _services.Log.GetHeadAsync(_lifetime.Token).ConfigureAwait(false);
                if (reason is null && point.Position > head)
                {
                    reason = RealtimeErrors.ResumeInvalid;
                }
                else if (reason is null && head - point.Position > Options.ResumeMaxScan)
                {
                    reason = RealtimeErrors.ResumeExpired;
                }
                else if (reason is null && await _services.Log.GetTailAsync(_lifetime.Token).ConfigureAwait(false) > point.Position + 1)
                {
                    reason = RealtimeErrors.ResumeExpired;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogResumeReadFailed(_services.Logger, exception, Id);
                reason ??= RealtimeErrors.ResumeUnavailable;
            }

            if (reason is null)
            {
                slot = await _services.ResumeGate.TryEnterAsync(_lifetime.Token).ConfigureAwait(false);
                if (!slot)
                {
                    reason = RealtimeErrors.ResumeUnavailable;
                }
            }

            if (reason is null)
            {
                using var deadline = new CancellationTokenSource(Options.ResumeTimeout, _services.Time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, deadline.Token);
                try
                {
                    result = await ReplayAsync(point.Position, head!.Value, linked.Token).ConfigureAwait(false);
                    reason = result.Reason;
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !_lifetime.IsCancellationRequested)
                {
                    reason = RealtimeErrors.ResumeUnavailable;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    LogResumeReadFailed(_services.Logger, exception, Id);
                    reason = RealtimeErrors.ResumeUnavailable;
                }
            }
        }
        finally
        {
            // 8 and 9: the flush, whatever ended the replay; nothing stays held.
            var (outcome, replayed) = Flush(reason, result, head);
            if (slot)
            {
                _services.ResumeGate.Release();
            }

            if (outcome is not null)
            {
                _services.Metrics.Resumed(outcome, replayed, Stopwatch.GetElapsedTime(started));
                LogResumed(_services.Logger, Id, outcome, replayed);
            }
        }
    }

    // 6 and 7: the rules loaded fresh after R, then one paged read of (P, R] for this project.
    private async Task<ReplayResult> ReplayAsync(long after, long upTo, CancellationToken cancellationToken)
    {
        var entry = _entry!;
        long epoch;
        lock (entry.Gate)
        {
            epoch = entry.Epoch;
        }

        ConnectionCaller caller;
        Subscription[] subscriptions;
        byte[] binding;
        lock (Gate)
        {
            caller = _caller!;
            subscriptions = [.. _subscriptions.Values];
            binding = _binding;
        }

        var frames = new List<(long Position, byte[] Frame)>();
        if (subscriptions.Length == 0)
        {
            return new ReplayResult(null, frames, epoch, caller);
        }

        ProjectRules rules;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Options.RulesLoadTimeout);
            rules = await ProjectRules.LoadAsync(_services.Schemas, _services.Buckets, ProjectId, epoch, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogSchemaFailed(_services.Logger, exception, Id);
            return new ReplayResult(RealtimeErrors.ResumeUnavailable, frames, epoch, caller);
        }

        // This connection's own subscriptions, keyed like the project's index, so the matcher sees only them.
        var index = subscriptions
            .GroupBy(s => s.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(s => new SubscriptionRef(this, s)).ToImmutableArray(), StringComparer.Ordinal);
        ImmutableArray<SubscriptionRef> CandidatesOf(string key) => index.TryGetValue(key, out var refs) ? refs : [];

        var delivery = _services.Delivery;
        var budget = Options.SendQueueBytes / 2;
        long bytes = 0;
        var position = after;
        while (position < upTo)
        {
            if (IsClosing)
            {
                return new ReplayResult(RealtimeErrors.ResumeUnavailable, [], epoch, caller);
            }

            var page = await _services.Log.ReadProjectWindowAsync(ProjectId, position, upTo, ResumeTypes, Options.DispatchBatchSize, cancellationToken).ConfigureAwait(false);
            foreach (var recorded in page)
            {
                position = recorded.Position;
                if (recorded.Event.ProjectId != ProjectId)
                {
                    continue;
                }

                if (Crosses(caller, recorded))
                {
                    return new ReplayResult(RealtimeErrors.ResumeChanged, [], epoch, caller);
                }

                var type = recorded.Event.Type;
                List<PlannedFrame> planned;
                if (RowEvents.Types.Contains(type))
                {
                    planned = delivery.PlanRow(rules, recorded, CandidatesOf, _ => caller);
                }
                else if (FileEvents.Types.Contains(type))
                {
                    planned = delivery.PlanFile(rules, recorded, CandidatesOf, _ => caller);
                }
                else if (AccountEvents.Types.Contains(type))
                {
                    planned = EventDelivery.PlanAccount(recorded, CandidatesOf, _ => caller);
                }
                else
                {
                    continue;
                }

                foreach (var frame in planned)
                {
                    var built = ServerFrames.Event([.. frame.Subscriptions.Select(s => s.Id)], frame.Body,
                        ResumeCursor.Issue(_services.KeyedHash, binding, recorded.Position, _services.Time.GetUtcNow()));
                    bytes += built.Length;
                    frames.Add((recorded.Position, built));
                    if (frames.Count > Math.Min(Options.ResumeMaxEvents, Options.SendQueueMessages / 2) || bytes > budget)
                    {
                        return new ReplayResult(RealtimeErrors.ResumeExpired, [], epoch, caller);
                    }
                }
            }

            if (page.Count < Options.DispatchBatchSize)
            {
                break;
            }
        }

        // A trim that ran during the read may have taken events from under it.
        if (await _services.Log.GetTailAsync(cancellationToken).ConfigureAwait(false) > after + 1)
        {
            return new ReplayResult(RealtimeErrors.ResumeExpired, [], epoch, caller);
        }

        return new ReplayResult(null, frames, epoch, caller);
    }

    // AC-7: a rules or bucket change (spec 0094: a database created or deleted too), an ending of the caller, any change to its own user, or for an end user any
    // signing key revocation, inside the gap: the replay stops and the client fetches again.
    private static bool Crosses(ConnectionCaller caller, RecordedEvent recorded)
    {
        var type = recorded.Event.Type;
        if (SchemaEvents.Types.Contains(type) || BucketEvents.Types.Contains(type))
        {
            return true;
        }

        if (!ControlEvents.Types.Contains(type))
        {
            return false;
        }

        if (ControlEvents.Apply(caller, recorded).Ending is not null)
        {
            return true;
        }

        if (caller.ActorType == ActorType.User && type == SigningKeyRevoked.Type)
        {
            return true;
        }

        return type == UserUpdated.Type && caller.UserId is { } user
            && recorded.Event.Payload.ValueKind == JsonValueKind.Object
            && recorded.Event.Payload.TryGetProperty("user_id", out var id)
            && UserId.TryParse(id.GetString(), null, out var updated) && updated == user;
    }

    // 8. Under the project entry's gate, then the connection's: the replay, resumed and the held frames, in that order.
    // Answers the metric outcome (null when the connection closed meanwhile) and the replayed count.
    private (string? Outcome, int Replayed) Flush(ErrorDefinition? reason, ReplayResult result, long? head)
    {
        var entry = _entry!;
        lock (entry.Gate)
        {
            lock (Gate)
            {
                try
                {
                    if (_close is not null)
                    {
                        return (null, 0);
                    }

                    var frames = result.Frames;
                    if (reason is null && (entry.Epoch != result.Epoch || !ReferenceEquals(_caller, result.Caller)))
                    {
                        reason = RealtimeErrors.ResumeChanged;
                    }

                    if (reason is null)
                    {
                        var messages = _queuedMessages + frames.Count + 1 + _hold.Count;
                        var bytes = _queuedBytes + frames.Sum(f => (long)f.Frame.Length) + 256 + _holdBytes;
                        if (messages > Options.SendQueueMessages || bytes > Options.SendQueueBytes)
                        {
                            reason = RealtimeErrors.ResumeExpired;
                        }
                    }

                    var r = head ?? _cursorFloor;
                    _cursorFloor = Math.Max(_cursorFloor, r);
                    if (reason is null)
                    {
                        foreach (var (_, frame) in frames)
                        {
                            TryEnqueue(frame);
                        }

                        TryEnqueue(ServerFrames.Resumed(null, frames.Count, CursorAt(r)));
                        _replayedTo = r;
                    }
                    else
                    {
                        TryEnqueue(ServerFrames.Resumed(reason.Code, 0, CursorAt(_cursorFloor)));
                    }

                    // Live frames held while replaying: after a complete replay only those above R (the replay sent the
                    // rest, or the check of now refused them), and every unsubscribed; after a failed one, all of them.
                    foreach (var held in _hold)
                    {
                        if (held.Unsubscribed || reason is not null || held.Position > r)
                        {
                            if (TryEnqueue(held.Frame) && !held.Unsubscribed)
                            {
                                _cursorFloor = Math.Max(_cursorFloor, held.Position);
                            }
                        }
                    }

                    var replayed = reason is null ? frames.Count : 0;
                    return (reason is null ? "complete" : reason.Code["realtime.resume_".Length..], replayed);
                }
                finally
                {
                    _resume = ResumeState.Done;
                    _hold.Clear();
                    _holdBytes = 0;
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Realtime connection {ConnectionId} resumed: {Outcome}, {Replayed} events replayed.")]
    private static partial void LogResumed(ILogger logger, Guid connectionId, string outcome, int replayed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Realtime connection {ConnectionId} could not read the event log for its resume.")]
    private static partial void LogResumeReadFailed(ILogger logger, Exception exception, Guid connectionId);
}
