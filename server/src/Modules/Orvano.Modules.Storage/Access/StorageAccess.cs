using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Storage.Buckets;

namespace Orvano.Modules.Storage.Access;

/// <summary>Which files of a bucket a list may show a caller (spec 0043, AC-8).</summary>
internal enum ReadScope
{
    /// <summary>None: the list answers <c>403</c> <c>storage.permission_denied</c>.</summary>
    None,

    /// <summary>Only files the caller owns (<c>owner</c> is the only read principal that matches).</summary>
    Own,

    /// <summary>Every file: the caller bypasses, or a read principal other than <c>owner</c> matches it.</summary>
    All,
}

/// <summary>
/// The one place storage decides who may touch a bucket's files (spec 0041, AC-6; spec 0043, AC-4), with the request's
/// <see cref="PermissionCaller"/> (spec 0030) and the bucket's stored rules. A bypass caller (server key, project member
/// on the <c>management</c> twins, agent with <c>admin</c>) may do everything; every other caller is checked with
/// <see cref="PermissionRules"/> and the file's owner. A bucket's <c>public</c> flag plays no part here: it only lets
/// plain URLs serve the bucket's files (AC-14).
/// </summary>
internal static class StorageAccess
{
    /// <summary>The bucket's stored rules. A list that no longer parses throws, so the request fails closed.</summary>
    public static PermissionRules RulesOf(BucketRecord bucket)
    {
        ArgumentNullException.ThrowIfNull(bucket);
        return bucket.Rules();
    }

    /// <summary>Whether the caller may see the bucket at all; otherwise every file action answers <c>storage.bucket_not_found</c>.</summary>
    public static bool CanSee(PermissionCaller caller, BucketRecord bucket)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return !RulesOf(bucket).IsClosedTo(caller);
    }

    /// <summary>Whether the rules can ever let the caller take the action on some file of the bucket (AC-5).</summary>
    public static bool CanEver(PermissionCaller caller, BucketRecord bucket, PermissionAction action) => RulesOf(bucket).CanEver(caller, action);

    public static bool CanRead(PermissionCaller caller, BucketRecord bucket, Guid? owner) => RulesOf(bucket).CanRead(caller, owner);

    public static bool CanCreate(PermissionCaller caller, BucketRecord bucket, Guid? owner) => RulesOf(bucket).CanCreate(caller, owner);

    public static bool CanUpdate(PermissionCaller caller, BucketRecord bucket, Guid? oldOwner, Guid? newOwner) =>
        RulesOf(bucket).CanUpdate(caller, oldOwner, newOwner);

    public static bool CanDelete(PermissionCaller caller, BucketRecord bucket, Guid? owner) => RulesOf(bucket).CanDelete(caller, owner);

    /// <summary>
    /// Which files a list shows the caller (AC-8). A read principal other than <c>owner</c> does not depend on the file,
    /// so one that matches shows every file; otherwise <c>owner</c> shows a user exactly the files it owns, and nothing
    /// else can match.
    /// </summary>
    public static ReadScope ReadScopeOf(PermissionCaller caller, BucketRecord bucket)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (caller.Bypass)
        {
            return ReadScope.All;
        }

        var read = RulesOf(bucket).Read;
        if (read.Any(p => p.Kind != PrincipalKind.Owner && p.Matches(caller, null)))
        {
            return ReadScope.All;
        }

        return caller.UserId is not null && read.Any(p => p.Kind == PrincipalKind.Owner) ? ReadScope.Own : ReadScope.None;
    }
}
