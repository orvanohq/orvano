using System.Text.Json;
using Orvano.Infrastructure.Events;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Realtime;

namespace Orvano.Modules.Realtime.Connections;

/// <summary>What a control event does to one connection's caller.</summary>
/// <param name="Caller">The caller after the event (the same one when the event is not about it).</param>
/// <param name="Ending">Set when the event ends the connection.</param>
/// <param name="CloseCode">The close code of the ending.</param>
internal readonly record struct ControlOutcome(ConnectionCaller Caller, ErrorDefinition? Ending, int CloseCode);

/// <summary>
/// The events that change or end a connection's caller (spec 0042, AC-11 to AC-13), applied by the dispatcher in log
/// order, and replayed from a connection's buffer after a check (the join barrier). Applying one twice is harmless.
/// </summary>
internal static class ControlEvents
{
    /// <summary>The control event types: they reach every connection of their project, checking ones included.</summary>
    public static IReadOnlySet<string> Types { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        UserSessionEnded.Type, UserDeleted.Type, UserUpdated.Type, SigningKeyRevoked.Type, SigningKeySuperseded.Type,
        ApiKeyRevoked.EventType, ApiKeyRolled.EventType, AgentTokenRevoked.EventType, ProjectDeleted.Type,
    };

    public static ControlOutcome Apply(ConnectionCaller caller, RecordedEvent recorded)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(recorded);
        var payload = recorded.Event.Payload;
        var same = new ControlOutcome(caller, null, 0);
        switch (recorded.Event.Type)
        {
            case ProjectDeleted.Type:
                return new ControlOutcome(caller, RealtimeErrors.ProjectGone, RealtimeCloseCodes.ProjectGone);
            case UserSessionEnded.Type when caller.SessionId is { } session:
                var ended = payload.Deserialize(OrvanoJsonContext.Default.UserSessionEnded);
                return ended?.SessionId == session ? End(caller, RealtimeErrors.SessionEnded) : same;
            case UserDeleted.Type when caller.UserId is { } user:
                return payload.Deserialize(OrvanoJsonContext.Default.UserDeleted)?.UserId == user ? End(caller, RealtimeErrors.SessionEnded) : same;
            case UserUpdated.Type when caller.UserId is { } user:
                var updated = payload.Deserialize(OrvanoJsonContext.Default.UserUpdated);
                if (updated is null || updated.UserId != user)
                {
                    return same;
                }

                return updated.Blocked ? End(caller, RealtimeErrors.SessionEnded) : new ControlOutcome(caller.WithLabels([.. updated.Labels]), null, 0);
            case SigningKeyRevoked.Type when caller.SigningKeyId is { } key:
                return payload.Deserialize(OrvanoJsonContext.Default.SigningKeyRevoked)?.SigningKeyId == key ? End(caller, RealtimeErrors.CredentialRevoked) : same;
            case SigningKeySuperseded.Type when caller.SigningKeyId is { } key:
                var superseded = payload.Deserialize(OrvanoJsonContext.Default.SigningKeySuperseded);
                return superseded?.SigningKeyId == key ? Earlier(caller, superseded.RetiresAt) : same;
            case ApiKeyRevoked.EventType when caller.ActorType == ActorType.ApiKey:
                return payload.Deserialize(OrvanoJsonContext.Default.ApiKeyRevoked)?.ApiKeyId.Value == caller.ActorId ? End(caller, RealtimeErrors.CredentialRevoked) : same;
            case ApiKeyRolled.EventType when caller.ActorType == ActorType.ApiKey:
                var rolled = payload.Deserialize(OrvanoJsonContext.Default.ApiKeyRolled);
                return rolled is not null && rolled.ApiKeyId.Value == caller.ActorId ? Earlier(caller, rolled.ExpiresAt) : same;
            case AgentTokenRevoked.EventType when caller.ActorType == ActorType.Agent:
                return payload.Deserialize(OrvanoJsonContext.Default.AgentTokenRevoked)?.AgentTokenId.Value == caller.ActorId ? End(caller, RealtimeErrors.CredentialRevoked) : same;
            default:
                return same;
        }
    }

    private static ControlOutcome End(ConnectionCaller caller, ErrorDefinition ending) => new(caller, ending, RealtimeCloseCodes.Credential);

    private static ControlOutcome Earlier(ConnectionCaller caller, DateTimeOffset at) =>
        caller.ExpiresAt is { } current && current <= at ? new ControlOutcome(caller, null, 0) : new ControlOutcome(caller.WithExpiry(at), null, 0);
}
