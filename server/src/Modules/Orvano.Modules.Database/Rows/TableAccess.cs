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
/// The checks made for a caller under rules before a request's query or body is read (spec 0032, AC-25), with the
/// evaluator spec 0030 proves equal to the policies. A row's owner is the caller, nobody or another user, so trying
/// those three owners covers every row the table can hold. Bypass callers skip both checks.
/// </summary>
internal static class TableAccess
{
    /// <summary>Whether no principal in any of the four lists can match the caller, for any row: the table looks missing.</summary>
    public static bool IsClosed(PermissionRules rules, PermissionCaller caller)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(caller);
        if (caller.Bypass)
        {
            return false;
        }

        var owners = Owners(caller);
        return !new[] { rules.Read, rules.Create, rules.Update, rules.Delete }.Any(list => list.Any(p => owners.Any(o => p.Matches(caller, o))));
    }

    /// <summary>Whether the rules can ever let the caller make this change to some row.</summary>
    public static bool CanEver(PermissionRules rules, PermissionCaller caller, RowAction action)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(caller);
        if (caller.Bypass)
        {
            return true;
        }

        var owners = Owners(caller);
        return action switch
        {
            RowAction.Read => owners.Any(o => rules.CanRead(caller, o)),
            RowAction.Create => rules.CanCreate(caller, caller.UserId),
            RowAction.Update => owners.Any(o => rules.CanUpdate(caller, o, o)),
            RowAction.Delete => owners.Any(o => rules.CanDelete(caller, o)),
            _ => false,
        };
    }

    private static Guid?[] Owners(PermissionCaller caller)
    {
        var other = Guid.CreateVersion7();
        return caller.UserId is { } self ? [self, null, other] : [null, other];
    }
}
