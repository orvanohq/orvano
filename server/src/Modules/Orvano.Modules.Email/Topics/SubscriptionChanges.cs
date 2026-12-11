using Npgsql;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.Topics;

/// <summary>What a caller asks of one user's row on one topic.</summary>
internal enum SubscriptionAction
{
    /// <summary>Make the row <c>subscribed</c>.</summary>
    Subscribe,

    /// <summary>Make the row <c>opted_out</c> (the user's own no).</summary>
    OptOut,

    /// <summary>Delete a <c>subscribed</c> row (a key or a member).</summary>
    Remove,
}

/// <summary>What became of the request.</summary>
internal enum SubscriptionOutcome
{
    Changed,
    Unchanged,

    /// <summary>A key asked to subscribe a user who opted out (AC-7): only the user may undo it.</summary>
    RefusedOptedOut,
}

/// <summary>The result of <see cref="SubscriptionChanges.ApplyAsync"/>: the outcome and the row as it stands after (null when there is none).</summary>
internal sealed record SubscriptionResult(SubscriptionOutcome Outcome, Subscription? Row);

/// <summary>
/// The consent rules of spec 0054 (AC-3 to AC-8, AC-19), in the one place every caller goes through: the user's own
/// calls, the unsubscribe link, a key and a member. The caller has set the wall and locked the topic row <c>FOR SHARE</c>
/// (lock order: topic, then subscription), and commits. A change writes its event and audit row with the same time.
/// </summary>
internal sealed class SubscriptionChanges(IOutboxWriter outbox, IAuditWriter audit)
{
    public async Task<SubscriptionResult> ApplyAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        OrganizationId? organization,
        ProjectId project,
        Topic topic,
        UserId user,
        SubscriptionAction action,
        string changedBy,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(topic);
        var current = await SubscriptionStore.LockAsync(connection, transaction, topic.Id, user, cancellationToken).ConfigureAwait(false);
        if (current is null && action != SubscriptionAction.Remove)
        {
            var state = action == SubscriptionAction.Subscribe ? SubscriptionStates.Subscribed : SubscriptionStates.OptedOut;
            var row = new Subscription(topic.Id, user, state, changedBy, now, now);
            if (await SubscriptionStore.TryInsertAsync(connection, transaction, project, row, cancellationToken).ConfigureAwait(false))
            {
                await RecordAsync(connection, transaction, organization, project, topic, action, changedBy, null, row, now, cancellationToken).ConfigureAwait(false);
                return new SubscriptionResult(SubscriptionOutcome.Changed, row);
            }

            // Another caller inserted the first row a moment ago: read it and apply the rules to it.
            current = await SubscriptionStore.LockAsync(connection, transaction, topic.Id, user, cancellationToken).ConfigureAwait(false);
        }

        if (current is null)
        {
            return new SubscriptionResult(SubscriptionOutcome.Unchanged, null);
        }

        switch (action)
        {
            case SubscriptionAction.Subscribe when current.State == SubscriptionStates.Subscribed:
            case SubscriptionAction.OptOut when current.State == SubscriptionStates.OptedOut:
            case SubscriptionAction.Remove when current.State == SubscriptionStates.OptedOut:
                return new SubscriptionResult(SubscriptionOutcome.Unchanged, current);

            case SubscriptionAction.Subscribe when changedBy != ChangedBy.User:
                return new SubscriptionResult(SubscriptionOutcome.RefusedOptedOut, current);

            case SubscriptionAction.Remove:
                await SubscriptionStore.DeleteAsync(connection, transaction, topic.Id, user, cancellationToken).ConfigureAwait(false);
                await RecordAsync(connection, transaction, organization, project, topic, action, changedBy, current, null, now, cancellationToken).ConfigureAwait(false);
                return new SubscriptionResult(SubscriptionOutcome.Changed, null);

            default:
                var state = action == SubscriptionAction.Subscribe ? SubscriptionStates.Subscribed : SubscriptionStates.OptedOut;
                var after = current with { State = state, ChangedBy = changedBy, UpdatedAt = now };
                await SubscriptionStore.UpdateAsync(connection, transaction, after, cancellationToken).ConfigureAwait(false);
                await RecordAsync(connection, transaction, organization, project, topic, action, changedBy, current, after, now, cancellationToken).ConfigureAwait(false);
                return new SubscriptionResult(SubscriptionOutcome.Changed, after);
        }
    }

    private async Task RecordAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        OrganizationId? organization,
        ProjectId project,
        Topic topic,
        SubscriptionAction action,
        string changedBy,
        Subscription? before,
        Subscription? after,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var definition = action switch
        {
            SubscriptionAction.Subscribe => TopicSubscriptionChanged.Subscribed,
            SubscriptionAction.OptOut => TopicSubscriptionChanged.OptedOut,
            _ => TopicSubscriptionChanged.Removed,
        };
        var row = after ?? before!;
        await outbox.WriteAsync(connection, transaction, definition, organization, project, null,
            new TopicSubscriptionChanged(project, topic.Id, topic.Key, row.UserId, changedBy),
            now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(definition.Type, "topic_subscription", $"{topic.Key}/{row.UserId}",
            AuditDiff.Of(before?.AuditFields(), after?.AuditFields()), organization, project, now), cancellationToken).ConfigureAwait(false);
    }
}
