using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Blobs;

/// <summary>
/// Where an unfinished resumable upload's bytes live (spec 0045, AC-15):
/// <c>projects/&lt;prj&gt;/&lt;bkt&gt;/uploads/&lt;upload id as 32 hex digits&gt;</c>, built only from typed IDs, under the
/// bucket's folder so a bucket or project delete removes it. Nothing from a request reaches it.
/// </summary>
internal readonly partial record struct UploadKey(ProjectId ProjectId, BucketId BucketId, UploadId UploadId)
{
    public const string Folder = "uploads";

    [GeneratedRegex("^projects/prj_[0-9a-z]{26}/bkt_[0-9a-z]{26}/uploads/[0-9a-f]{32}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Grammar();

    /// <summary>The key as a relative path with <c>/</c> separators.</summary>
    public string Path => $"{BucketPrefix.Of(ProjectId, BucketId).Path}/{Folder}/{UploadId.Value:N}";

    /// <summary>Whether a relative path matches the key grammar.</summary>
    public static bool IsWellFormed(string path) => Grammar().IsMatch(path);

    /// <summary>Reads a key back from its path (the sweep lists paths).</summary>
    public static bool TryParse(string path, [NotNullWhen(true)] out UploadKey? key)
    {
        key = null;
        if (!IsWellFormed(path))
        {
            return false;
        }

        var parts = path.Split('/');
        var upload = Guid.ParseExact(parts[4], "N");
        if (!ProjectId.TryParse(parts[1], null, out var project) || !BucketId.TryParse(parts[2], null, out var bucket) || upload == Guid.Empty)
        {
            return false;
        }

        key = new UploadKey(project, bucket, UploadId.From(upload));
        return true;
    }

    public override string ToString() => Path;
}
