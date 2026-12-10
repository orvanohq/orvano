namespace Orvano.Wire.Events;

// The realtime events of spec 0044: room rule changes. Two parts and no resource; the audit row names the prefix.
// The dispatcher reads them from the log to load a project's room rules again at their place in it.

/// <summary>A room rule was created (spec 0044).</summary>
/// <param name="Prefix">The room prefix the rule covers: <c>*</c>, or 1 to 8 room segments.</param>
/// <param name="Join">Who may subscribe to <c>presence.{room}</c> and <c>broadcast.{room}</c>, normalized.</param>
/// <param name="Send">Who may track presence and broadcast, normalized.</param>
public sealed record RoomRuleCreated(string Prefix, IReadOnlyList<string> Join, IReadOnlyList<string> Send)
{
    /// <summary>The event type.</summary>
    public const string Type = "room_rule.created";

    /// <summary>The definition.</summary>
    public static EventDefinition<RoomRuleCreated> Definition { get; } = new(
        Type,
        "A room rule was created",
        "Sent when a project gains a realtime room rule, with its prefix and its join and send lists. Live subscriptions to rooms under the prefix are checked again at this point in the log.",
        OrvanoJsonContext.Default.RoomRuleCreated);
}

/// <summary>A room rule's lists changed (spec 0044).</summary>
/// <param name="Prefix">The room prefix.</param>
/// <param name="Join">Who may join after the change.</param>
/// <param name="Send">Who may send after the change.</param>
public sealed record RoomRuleUpdated(string Prefix, IReadOnlyList<string> Join, IReadOnlyList<string> Send)
{
    /// <summary>The event type.</summary>
    public const string Type = "room_rule.updated";

    /// <summary>The definition.</summary>
    public static EventDefinition<RoomRuleUpdated> Definition { get; } = new(
        Type,
        "A room rule changed",
        "Sent when a realtime room rule's join or send list changes, with the lists after the change. A subscription that can no longer join is ended, and a member that can no longer send leaves the room.",
        OrvanoJsonContext.Default.RoomRuleUpdated);
}

/// <summary>A room rule was deleted (spec 0044).</summary>
/// <param name="Prefix">The room prefix.</param>
/// <param name="Join">Who could join before the delete.</param>
/// <param name="Send">Who could send before the delete.</param>
public sealed record RoomRuleDeleted(string Prefix, IReadOnlyList<string> Join, IReadOnlyList<string> Send)
{
    /// <summary>The event type.</summary>
    public const string Type = "room_rule.deleted";

    /// <summary>The definition.</summary>
    public static EventDefinition<RoomRuleDeleted> Definition { get; } = new(
        Type,
        "A room rule was deleted",
        "Sent when a realtime room rule is deleted, with the lists it held. Rooms under its prefix fall back to a shorter prefix, the * rule or the default (signed in users).",
        OrvanoJsonContext.Default.RoomRuleDeleted);
}
