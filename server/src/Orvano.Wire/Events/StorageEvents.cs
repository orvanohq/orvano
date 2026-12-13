using System.Text.Json;
using System.Text.Json.Serialization;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The storage events of spec 0041. Bucket events have two parts and no resource, so their topics never meet a file's;
// file events name the bucket as their resource (topic storage.<bucket>.<action>) and carry the whole file, so a
// realtime or webhook delivery needs no second read.

/// <summary>A bucket was created (spec 0041).</summary>
/// <param name="BucketId">The new bucket.</param>
/// <param name="Name">Its name, which never changes.</param>
/// <param name="MaxFileSize">The largest file it takes, in bytes.</param>
/// <param name="AllowedMimeTypes">The types it takes, sorted; empty for any type.</param>
/// <param name="Public">Whether it serves plain URLs.</param>
/// <param name="Rules">Who may read, upload, change and delete its files (spec 0043).</param>
public sealed record BucketCreated(BucketId BucketId, string Name, long MaxFileSize, IReadOnlyList<string> AllowedMimeTypes, bool Public, BucketRulesEvent Rules)
{
    /// <summary>The event type.</summary>
    public const string Type = "bucket.created";

    /// <summary>The definition.</summary>
    public static EventDefinition<BucketCreated> Definition { get; } = new(
        Type,
        "A bucket was created",
        "Sent when a storage bucket is created, with its name, size limit, allowed types, public flag and rules.",
        OrvanoJsonContext.Default.BucketCreated);
}

/// <summary>A bucket's settings changed (spec 0041).</summary>
/// <param name="BucketId">The bucket.</param>
/// <param name="Name">Its name.</param>
/// <param name="MaxFileSize">The largest file it takes after the change, in bytes.</param>
/// <param name="AllowedMimeTypes">The types it takes after the change, sorted; empty for any type.</param>
/// <param name="Public">Whether it serves plain URLs after the change.</param>
/// <param name="Rules">Its rules after the change (spec 0043).</param>
public sealed record BucketUpdated(BucketId BucketId, string Name, long MaxFileSize, IReadOnlyList<string> AllowedMimeTypes, bool Public, BucketRulesEvent Rules)
{
    /// <summary>The event type.</summary>
    public const string Type = "bucket.updated";

    /// <summary>The definition.</summary>
    public static EventDefinition<BucketUpdated> Definition { get; } = new(
        Type,
        "A bucket changed",
        "Sent when a bucket's size limit, allowed types, public flag or rules change, with the settings after the change. Files already stored are not checked again.",
        OrvanoJsonContext.Default.BucketUpdated);
}

/// <summary>A bucket's rules in a storage event: the four principal lists the API answers (spec 0043).</summary>
/// <param name="Read">Who may read its files.</param>
/// <param name="Create">Who may upload files.</param>
/// <param name="Update">Who may change a file.</param>
/// <param name="Delete">Who may delete a file.</param>
public sealed record BucketRulesEvent(IReadOnlyList<string> Read, IReadOnlyList<string> Create, IReadOnlyList<string> Update, IReadOnlyList<string> Delete);

/// <summary>A bucket and every file in it were deleted (spec 0041).</summary>
/// <param name="BucketId">The deleted bucket.</param>
/// <param name="Name">Its name.</param>
/// <param name="FileCount">How many files it held; none of them sends its own event.</param>
/// <param name="ApprovalId">The approval this delete ran for (spec 0067), or <see langword="null"/> (left out) for a direct delete.</param>
public sealed record BucketDeleted(
    BucketId BucketId,
    string Name,
    long FileCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ApprovalId? ApprovalId = null)
{
    /// <summary>The event type.</summary>
    public const string Type = "bucket.deleted";

    /// <summary>The definition.</summary>
    public static EventDefinition<BucketDeleted> Definition { get; } = new(
        Type,
        "A bucket was deleted",
        "Sent when a bucket is deleted together with every file in it. The files send no events of their own; file_count says how many there were.",
        OrvanoJsonContext.Default.BucketDeleted);
}

/// <summary>A file was uploaded (spec 0041).</summary>
/// <param name="File">The new file, as the API answers it.</param>
public sealed record StoredFileCreated(StoredFileEvent File)
{
    /// <summary>The event type.</summary>
    public const string Type = "storage.file.created";

    /// <summary>The definition, with the resource noun <c>bucket</c>.</summary>
    public static EventDefinition<StoredFileCreated> Definition { get; } = new(
        Type,
        "A file was uploaded",
        "Sent when a file is uploaded into a bucket. file holds the file as the API answers it; the resource is the bucket's name.",
        OrvanoJsonContext.Default.StoredFileCreated,
        resource: "bucket");
}

/// <summary>A file's bytes were replaced or its name, metadata or owner changed (spec 0041).</summary>
/// <param name="File">The file after the change.</param>
/// <param name="ContentReplaced">Whether the bytes were replaced (size, type and SHA-256 may have changed).</param>
/// <param name="OldOwnerId">The owner before the change, so a subscriber can tell a file leaving its view.</param>
public sealed record StoredFileUpdated(StoredFileEvent File, bool ContentReplaced, UserId? OldOwnerId)
{
    /// <summary>The event type.</summary>
    public const string Type = "storage.file.updated";

    /// <summary>The definition, with the resource noun <c>bucket</c>.</summary>
    public static EventDefinition<StoredFileUpdated> Definition { get; } = new(
        Type,
        "A file changed",
        "Sent when a file's bytes are replaced (content_replaced true) or its name, metadata or owner change. file holds the file after the change and old_owner_id the owner before it; the resource is the bucket's name.",
        OrvanoJsonContext.Default.StoredFileUpdated,
        resource: "bucket");
}

/// <summary>A file was deleted (spec 0041).</summary>
/// <param name="File">The file as it was.</param>
public sealed record StoredFileDeleted(StoredFileEvent File)
{
    /// <summary>The event type.</summary>
    public const string Type = "storage.file.deleted";

    /// <summary>The definition, with the resource noun <c>bucket</c>.</summary>
    public static EventDefinition<StoredFileDeleted> Definition { get; } = new(
        Type,
        "A file was deleted",
        "Sent when one file is deleted. Deleting a bucket sends bucket.deleted instead of one event per file. file holds the file as it was; the resource is the bucket's name.",
        OrvanoJsonContext.Default.StoredFileDeleted,
        resource: "bucket");
}

/// <summary>A file in a storage event: the same fields the API answers.</summary>
/// <param name="Id">The file.</param>
/// <param name="Bucket">The bucket's name.</param>
/// <param name="BucketId">The bucket.</param>
/// <param name="Name">The file's name.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="MimeType">Its stored type.</param>
/// <param name="Sha256">The SHA-256 of its bytes, lowercase hex.</param>
/// <param name="OwnerId">The app user who owns it, or <see langword="null"/>.</param>
/// <param name="Metadata">Your JSON object, <c>{}</c> when none.</param>
/// <param name="CreatedAt">When it was uploaded.</param>
/// <param name="UpdatedAt">When it last changed.</param>
public sealed record StoredFileEvent(
    FileId Id, string Bucket, BucketId BucketId, string Name, long Size, string MimeType, string Sha256, UserId? OwnerId, JsonElement Metadata,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
