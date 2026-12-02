using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Events;
using Orvano.Wire;
using Orvano.Wire.Events;

namespace Orvano.Modules.Auth.Accounts;

/// <summary>
/// <c>auth_members</c> (spec 0011): the Auth side of membership changes. On <c>member.added</c> it clears the account's
/// <c>pending_role</c>, bookkeeping that mirrors an event that already exists (a named exception to the outbox rule,
/// like the session touch). Database work only, safe to repeat.
/// </summary>
internal sealed class AuthMembersConsumer : IEventConsumer
{
    private const string ClearPending = "UPDATE auth.accounts SET pending_role = NULL WHERE id = $1 AND pending_role IS NOT NULL";

    public string Name => "auth_members";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [MemberAdded.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            if (recorded.Event.Type != MemberAdded.Type)
            {
                continue;
            }

            var added = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.MemberAdded)
                ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no member.added payload.");
            await using var command = new NpgsqlCommand(ClearPending, context.Connection, context.Transaction);
            command.Parameters.Add(new NpgsqlParameter { Value = added.AccountId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
