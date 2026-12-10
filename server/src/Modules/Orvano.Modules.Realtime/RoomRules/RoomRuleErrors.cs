using Orvano.Wire.Errors;

namespace Orvano.Modules.Realtime.RoomRules;

/// <summary>The room rule endpoints' own codes (spec 0044, "New codes").</summary>
internal static class RoomRuleErrors
{
    private const string Docs = "/docs/realtime/room-rules/";

    public static readonly ErrorDefinition NotFound = new("realtime.room_rule_not_found", 404, "Room rule not found",
        "The project has no room rule with this prefix. Rooms under it use a shorter prefix's rule, the * rule, or the default: signed in users may join and send.",
        "List the project's room rules. A prefix is * or 1 to 8 room segments joined by dots, matched case sensitively.",
        Docs);

    public static readonly ErrorDefinition Exists = new("realtime.room_rule_exists", 409, "Room rule exists",
        "The project already has a room rule with this prefix. A prefix has at most one rule.",
        "Change the existing rule with room_rule.update instead.",
        Docs);

    public static readonly ErrorDefinition LimitReached = new("realtime.room_rule_limit", 409, "Too many room rules",
        "The project already holds 100 room rules, the most allowed.",
        "Delete rules you no longer need, or cover several rooms with a shorter prefix.",
        Docs);

    public static IReadOnlyList<ErrorDefinition> All { get; } = [NotFound, Exists, LimitReached];
}
