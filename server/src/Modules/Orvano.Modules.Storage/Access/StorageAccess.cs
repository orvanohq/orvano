using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Storage.Buckets;

namespace Orvano.Modules.Storage.Access;

/// <summary>
/// The one place storage decides who may touch a bucket's files (spec 0041, AC-6), with the request's
/// <see cref="PermissionCaller"/> (spec 0030) and the bucket's rules. In this feature every bucket's rules are
/// <see cref="PermissionRules.Empty"/>: a bypass caller (server key, project member, agent with <c>admin</c>) may do
/// everything, and a caller under rules (app user, guest, agent without <c>admin</c>) sees no bucket at all. Feature 43
/// stores rules per bucket and changes only <see cref="RulesOf"/>.
/// </summary>
internal static class StorageAccess
{
    /// <summary>The bucket's rules: always empty until feature 43.</summary>
    public static PermissionRules RulesOf(BucketRecord bucket)
    {
        ArgumentNullException.ThrowIfNull(bucket);
        return PermissionRules.Empty;
    }

    /// <summary>Whether the caller may see the bucket at all; otherwise every file action answers <c>storage.bucket_not_found</c>.</summary>
    public static bool CanSee(PermissionCaller caller, BucketRecord bucket)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var rules = RulesOf(bucket);
        return caller.Bypass || rules.Read.Count > 0 || rules.Create.Count > 0 || rules.Update.Count > 0 || rules.Delete.Count > 0;
    }

    public static bool CanRead(PermissionCaller caller, BucketRecord bucket, Guid? owner) => RulesOf(bucket).CanRead(caller, owner);

    public static bool CanCreate(PermissionCaller caller, BucketRecord bucket, Guid? owner) => RulesOf(bucket).CanCreate(caller, owner);

    public static bool CanUpdate(PermissionCaller caller, BucketRecord bucket, Guid? oldOwner, Guid? newOwner) =>
        RulesOf(bucket).CanUpdate(caller, oldOwner, newOwner);

    public static bool CanDelete(PermissionCaller caller, BucketRecord bucket, Guid? owner) => RulesOf(bucket).CanDelete(caller, owner);
}
