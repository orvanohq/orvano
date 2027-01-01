using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Events;
using Orvano.Modules.Realtime.Channels;
using Orvano.Modules.Realtime.Dispatch;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Realtime.Inspector;

/// <summary>What one inspector read asks for, already checked.</summary>
/// <param name="Point">The verified cursor.</param>
/// <param name="Limit">The most events to return.</param>
/// <param name="Channel">The channel filter, or null for every channel.</param>
/// <param name="Types">The event types to read (the filter's, or every type the channel kind carries).</param>
internal sealed record InspectorQuery(InspectorPoint Point, int Limit, ChannelName? Channel, IReadOnlyCollection<string> Types);

/// <summary>What one read found: the events, the next position, whether it reached the head, and whether it skipped.</summary>
internal sealed record InspectorResult(IReadOnlyList<InspectedEvent> Events, long Next, bool CaughtUp, bool Gap);

/// <summary>
/// One inspector read (spec 0050, "Read"): the head and tail, the gap rule, then one bounded window of the project's
/// log, walked in order through the channel filter and <see cref="EventDelivery.InspectBody"/>, stopped by the event
/// limit and the byte bound. The next position is always the last row consumed, so a stop never skips a row.
/// </summary>
internal sealed class InspectorReader(IEventLog log, EventDelivery delivery, IOptions<RealtimeOptions> options, TimeProvider time)
{
    /// <summary>The 13 types realtime delivers, in a fixed order: rows, files, then the account channel's.</summary>
    public static IReadOnlyList<string> AllTypes { get; } =
    [
        RowCreated.Type, RowUpdated.Type, RowDeleted.Type,
        StoredFileCreated.Type, StoredFileUpdated.Type, StoredFileDeleted.Type,
        UserUpdated.Type, UserEmailVerified.Type, UserPasswordChanged.Type, UserIdentityLinked.Type, UserIdentityRemoved.Type,
        UserSessionCreated.Type, UserSessionEnded.Type,
    ];

    /// <summary>The types a channel kind can carry.</summary>
    public static IReadOnlyList<string> TypesOf(ChannelKind kind) => kind switch
    {
        ChannelKind.Table or ChannelKind.Row => [.. AllTypes.Take(3)],
        ChannelKind.Storage => [.. AllTypes.Skip(3).Take(3)],
        _ => [.. AllTypes.Skip(6)],
    };

    /// <summary>Reads the window after the cursor. Throws <see cref="TimeoutException"/> when the log query passes <c>InspectorReadTimeout</c>.</summary>
    public async Task<InspectorResult> ReadAsync(ProjectId project, InspectorQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var settings = options.Value;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(settings.InspectorReadTimeout);

        // The deadline ends the read, so its commands wait a little longer than it, whatever Npgsql's default is.
        var wait = settings.InspectorReadTimeout + StatementLimit.Grace;
        try
        {
            var head = await log.GetHeadAsync(deadline.Token, wait).ConfigureAwait(false);
            var tail = await log.GetTailAsync(deadline.Token, wait).ConfigureAwait(false);
            var position = query.Point.Position;
            var stale = query.Point.IssuedAt + settings.InspectorCatchUp < time.GetUtcNow();
            var trimmed = tail > 0 ? position < tail - 1 : position < head;
            if (stale || trimmed || position > head)
            {
                return new InspectorResult([], head, CaughtUp: true, Gap: true);
            }

            var upTo = Math.Min(head, position + settings.InspectorMaxScan);
            var rows = await log.ReadProjectWindowAsync(project, position, upTo, query.Types, query.Limit + 1, deadline.Token, wait).ConfigureAwait(false);
            var kept = new List<InspectedEvent>();
            var bytes = 0L;
            var next = position;
            var consumed = 0;
            foreach (var row in rows)
            {
                if (kept.Count == query.Limit)
                {
                    break;
                }

                var inspected = delivery.InspectBody(row);
                if (inspected is not null && Matches(query.Channel, inspected))
                {
                    var size = inspected.Body.Bytes.Length;
                    if (kept.Count > 0 && bytes + size > settings.InspectorMaxReadBytes)
                    {
                        break;
                    }

                    kept.Add(inspected);
                    bytes += size;
                }

                next = row.Position;
                consumed++;
            }

            // Every row of the window was consumed: the read covered it all, up to upTo.
            if (consumed == rows.Count && rows.Count <= query.Limit)
            {
                next = upTo;
            }

            return new InspectorResult(kept, next, CaughtUp: next == head, Gap: false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The inspector's log read passed Realtime:InspectorReadTimeout.");
        }
    }

    private static bool Matches(ChannelName? channel, InspectedEvent inspected) => channel?.Kind switch
    {
        null => true,
        ChannelKind.Table => inspected.Table == channel.TableKey,
        ChannelKind.Row => inspected.Table == channel.TableKey && inspected.RowId == channel.RowId,
        ChannelKind.Storage => inspected.Bucket == channel.Bucket,
        ChannelKind.Account => inspected.Table is null && inspected.Bucket is null,
        _ => false,
    };
}
