using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Auth.Invitations;
using Orvano.Wire;
using Orvano.Wire.Events;

namespace Orvano.Modules.Auth.Accounts;

/// <summary>
/// <c>auth_members</c> (spec 0011): the Auth side of membership changes. On <c>member.added</c> it clears the account's
/// <c>pending_role</c>, bookkeeping that mirrors an event that already exists (a named exception to the outbox rule,
/// like the session touch). On <c>member.role_changed</c> off <c>admin</c> it revokes every invitation that account
/// made (<c>inviter_demoted</c>). On <c>member.removed</c> it queues <c>auth.delete_account</c>. Database work only,
/// safe to repeat.
/// </summary>
internal sealed class AuthMembersConsumer(IJobQueue queue, IOutboxWriter outbox, IAuditWriter audit, TimeProvider time) : IEventConsumer
{
    private const string ClearPending = "UPDATE auth.accounts SET pending_role = NULL WHERE id = $1 AND pending_role IS NOT NULL";

    public string Name => "auth_members";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [MemberAdded.Definition, MemberRoleChanged.Definition, MemberRemoved.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            switch (recorded.Event.Type)
            {
                case MemberAdded.Type:
                    var added = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.MemberAdded)
                        ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no member.added payload.");
                    await using (var command = new NpgsqlCommand(ClearPending, context.Connection, context.Transaction))
                    {
                        command.Parameters.Add(new NpgsqlParameter { Value = added.AccountId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
                        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }

                    break;

                case MemberRoleChanged.Type:
                    var changed = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.MemberRoleChanged)
                        ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no member.role_changed payload.");
                    if (changed.From == "admin" && changed.To != "admin")
                    {
                        await InvitationRevoker.RevokeByInviterAsync(context.Connection, context.Transaction, outbox, audit, changed.AccountId,
                            RevokeReasons.InviterDemoted, changed.OrganizationId, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
                    }

                    break;

                case MemberRemoved.Type:
                    var removed = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.MemberRemoved)
                        ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no member.removed payload.");
                    await AccountJobs.EnqueueAsync(queue, context.Connection, context.Transaction, removed.AccountId, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
    }
}
