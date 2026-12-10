using Orvano.Infrastructure.Permissions;

namespace Orvano.Modules.Database.Rows;

internal enum RowAction
{
    Read,
    Create,
    Update,
    Delete,
}

/// <summary>
/// The checks made for a caller under rules before a request's query or body is read (spec 0032, AC-25). Both live in
/// the permission engine (<see cref="PermissionRules.IsClosedTo"/> and <see cref="PermissionRules.CanEver"/>, spec
/// 0043), so tables and buckets answer alike. Bypass callers skip both checks.
/// </summary>
internal static class TableAccess
{
    /// <summary>Whether no principal in any of the four lists can match the caller, for any row: the table looks missing.</summary>
    public static bool IsClosed(PermissionRules rules, PermissionCaller caller)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return rules.IsClosedTo(caller);
    }

    /// <summary>Whether the rules can ever let the caller make this change to some row.</summary>
    public static bool CanEver(PermissionRules rules, PermissionCaller caller, RowAction action)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return rules.CanEver(caller, action switch
        {
            RowAction.Read => PermissionAction.Read,
            RowAction.Create => PermissionAction.Create,
            RowAction.Update => PermissionAction.Update,
            RowAction.Delete => PermissionAction.Delete,
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown action."),
        });
    }
}
