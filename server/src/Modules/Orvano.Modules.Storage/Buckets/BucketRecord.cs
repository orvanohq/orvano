using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Buckets;

/// <summary>
/// A bucket row (spec 0041, "Data model"): a named place for files in one project, with its size limit, the types it
/// takes and its public flag. The name is the route key and never changes.
/// </summary>
internal sealed class BucketRecord
{
    private BucketRecord()
    {
    }

    public BucketId Id { get; private set; }

    public ProjectId ProjectId { get; private set; }

    public string Name { get; private set; } = "";

    public long MaxFileSize { get; private set; }

    public string[] AllowedMimeTypes { get; private set; } = [];

    public bool Public { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>A new bucket from values its rules already checked.</summary>
    public static BucketRecord Create(ProjectId projectId, string name, long maxFileSize, string[] allowedMimeTypes, bool isPublic, DateTimeOffset now) =>
        new()
        {
            Id = BucketId.New(),
            ProjectId = projectId,
            Name = name,
            MaxFileSize = maxFileSize,
            AllowedMimeTypes = allowedMimeTypes,
            Public = isPublic,
            CreatedAt = now,
            UpdatedAt = now,
        };

    /// <summary>Applies the given changes (each already checked) and answers the names of the fields that changed.</summary>
    public IReadOnlyList<string> Change(long? maxFileSize, string[]? allowedMimeTypes, bool? isPublic, DateTimeOffset now)
    {
        var changed = new List<string>();
        if (maxFileSize is { } size && size != MaxFileSize)
        {
            MaxFileSize = size;
            changed.Add("max_file_size");
        }

        if (allowedMimeTypes is not null && !allowedMimeTypes.SequenceEqual(AllowedMimeTypes, StringComparer.Ordinal))
        {
            AllowedMimeTypes = allowedMimeTypes;
            changed.Add("allowed_mime_types");
        }

        if (isPublic is { } flag && flag != Public)
        {
            Public = flag;
            changed.Add("public");
        }

        if (changed.Count > 0)
        {
            UpdatedAt = now;
        }

        return changed;
    }

    /// <summary>The fields an audit diff shows.</summary>
    public IReadOnlyList<(string Name, object? Value)> Fields() =>
        [("name", Name), ("max_file_size", MaxFileSize), ("allowed_mime_types", AllowedMimeTypes), ("public", Public)];
}
