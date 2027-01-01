using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Blobs;

/// <summary>
/// Where a file's bytes live in the blob store (spec 0041, AC-10): <c>projects/&lt;prj&gt;/&lt;bkt&gt;/&lt;xx&gt;/&lt;blob&gt;</c>,
/// built only from typed IDs, where <c>xx</c> is the blob ID's last two hex digits. Nothing from a request reaches it.
/// </summary>
internal readonly partial record struct BlobKey(ProjectId ProjectId, BucketId BucketId, Guid BlobId)
{
    [GeneratedRegex("^projects/prj_[0-9a-z]{26}/bkt_[0-9a-z]{26}/[0-9a-f]{2}/[0-9a-f]{32}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Grammar();

    /// <summary>The key as a relative path with <c>/</c> separators.</summary>
    public string Path
    {
        get
        {
            var blob = BlobId.ToString("N");
            return $"{BucketPrefix.Of(ProjectId, BucketId).Path}/{blob[^2..]}/{blob}";
        }
    }

    /// <summary>Whether a relative path matches the key grammar.</summary>
    public static bool IsWellFormed(string path) => Grammar().IsMatch(path);

    /// <summary>Reads a key back from its path (the sweep lists paths).</summary>
    public static bool TryParse(string path, [NotNullWhen(true)] out BlobKey? key)
    {
        key = null;
        if (!IsWellFormed(path))
        {
            return false;
        }

        var parts = path.Split('/');
        var blob = Guid.ParseExact(parts[4], "N");
        if (!ProjectId.TryParse(parts[1], null, out var project) || !BucketId.TryParse(parts[2], null, out var bucket)
            || !string.Equals(parts[3], parts[4][^2..], StringComparison.Ordinal))
        {
            return false;
        }

        key = new BlobKey(project, bucket, blob);
        return true;
    }

    public override string ToString() => Path;
}

/// <summary>A folder of blobs: a whole project's, or one bucket's.</summary>
internal readonly partial record struct BucketPrefix(string Path)
{
    [GeneratedRegex("^projects/prj_[0-9a-z]{26}(/bkt_[0-9a-z]{26})?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex Grammar();

    public static BucketPrefix Of(ProjectId projectId) => new($"projects/{projectId}");

    public static BucketPrefix Of(ProjectId projectId, BucketId bucketId) => new($"projects/{projectId}/{bucketId}");

    public static bool IsWellFormed(string path) => Grammar().IsMatch(path);

    public override string ToString() => Path;
}
