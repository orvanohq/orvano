using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

/// <summary>Who caused an event (spec 0008): the actor's type and prefixed ID, never a name or an email.</summary>
/// <param name="Type">The kind of caller.</param>
/// <param name="Id">
/// The prefixed ID that fits the type: <c>acc_</c> for an account, <c>usr_</c> for a user, <c>key_</c> for an API key,
/// <c>agt_</c> for an agent, <c>fnc_</c> for a function. <see langword="null"/> for <see cref="ActorType.System"/> and <see cref="ActorType.Anonymous"/> (a guest, spec 0032).
/// </param>
public sealed record EventActor(ActorType Type, string? Id)
{
    /// <summary>
    /// Builds the actor from a stored type and UUID. Throws <see cref="ArgumentException"/> when the ID is missing for
    /// any type but <see cref="ActorType.System"/> and <see cref="ActorType.Anonymous"/>.
    /// </summary>
    public static EventActor From(ActorType type, Guid? id)
    {
        if (type is ActorType.System or ActorType.Anonymous)
        {
            return new EventActor(type, null);
        }

        if (id is not { } value || value == Guid.Empty)
        {
            throw new ArgumentException($"An actor of type {type.ToName()} needs an ID.", nameof(id));
        }

        var text = type switch
        {
            ActorType.Account => AccountId.From(value).ToString(),
            ActorType.User => UserId.From(value).ToString(),
            ActorType.ApiKey => ApiKeyId.From(value).ToString(),
            ActorType.Agent => AgentTokenId.From(value).ToString(),
            ActorType.Function => FunctionId.From(value).ToString(),
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown actor type."),
        };
        return new EventActor(type, text);
    }
}
