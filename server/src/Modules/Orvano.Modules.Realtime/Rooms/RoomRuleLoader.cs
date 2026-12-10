using Microsoft.Extensions.Logging;
using Orvano.Modules.Realtime.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Realtime.Rooms;

/// <summary>Loads one project's room rules within <c>Realtime:RulesLoadTimeout</c> (spec 0044, "Room rules", Loading).</summary>
internal static partial class RoomRuleLoader
{
    public static async Task<RoomRuleSet> LoadAsync(RoomRuleStore store, ProjectId projectId, long epoch, TimeSpan timeout, ILogger logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var rows = await store.LoadAsync(projectId, deadline.Token).ConfigureAwait(false);
        var rules = RoomRuleSet.From(rows, epoch);
        foreach (var prefix in rules.Unparsable)
        {
            LogUnparsable(logger, projectId.ToString(), prefix);
        }

        return rules;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A room rule with prefix {Prefix} in project {ProjectId} does not parse; realtime refuses every caller under rules in its rooms.")]
    private static partial void LogUnparsable(ILogger logger, string projectId, string prefix);
}
