namespace Orvano.Wire;

/// <summary>Who made a change: written into every outbox event and audit row.</summary>
/// <param name="Type">The kind of caller.</param>
/// <param name="Id">The caller's UUID. Null only for <see cref="ActorType.System"/>.</param>
/// <param name="Name">A readable name for the audit log, such as an email address.</param>
public sealed record Actor(ActorType Type, Guid? Id, string? Name)
{
    /// <summary>Orvano itself. Background jobs set this on purpose.</summary>
    public static Actor System { get; } = new(ActorType.System, null, null);
}
