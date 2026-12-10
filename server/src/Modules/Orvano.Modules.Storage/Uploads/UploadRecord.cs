using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Uploads;

/// <summary>
/// A resumable upload (spec 0045, "Data model"): working state with no event and no audit row (AC-17), bound to its
/// creator, holding the owner, name, declared type and metadata fixed at create, the bytes received so far, and the
/// lease of the one append writing it. Its bytes live in the blob store under its <see cref="Blobs.UploadKey"/>.
/// </summary>
internal sealed class UploadRecord
{
    public const string Receiving = "receiving";

    public const string Finished = "finished";

    private UploadRecord()
    {
    }

    public UploadId Id { get; private set; }

    public ProjectId ProjectId { get; private set; }

    public BucketId BucketId { get; private set; }

    /// <summary>The creator's actor type: <c>user</c>, <c>api_key</c>, <c>agent</c> or <c>account</c>.</summary>
    public string CreatorType { get; private set; } = "";

    public Guid CreatorId { get; private set; }

    public string Name { get; private set; } = "";

    /// <summary>The declared type, well formed and lowercased, or null.</summary>
    public string? DeclaredType { get; private set; }

    public UserId? OwnerId { get; private set; }

    /// <summary>The caller's JSON object, as text (a <c>jsonb</c> column).</summary>
    public string Metadata { get; private set; } = "{}";

    public long Length { get; private set; }

    /// <summary>The bytes stored and recorded: the offset. Never the length while receiving.</summary>
    public long Received { get; private set; }

    public string State { get; private set; } = Receiving;

    public FileId? FileId { get; private set; }

    public Guid? LeaseId { get; private set; }

    public DateTimeOffset? LeaseUntil { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    public bool IsFinished => State == Finished;

    public static UploadRecord Create(UploadId id, ProjectId projectId, BucketId bucketId, string creatorType, Guid creatorId, string name, string? declaredType,
        UserId? ownerId, string metadata, long length, DateTimeOffset now, DateTimeOffset expiresAt) =>
        new()
        {
            Id = id,
            ProjectId = projectId,
            BucketId = bucketId,
            CreatorType = creatorType,
            CreatorId = creatorId,
            Name = name,
            DeclaredType = declaredType,
            OwnerId = ownerId,
            Metadata = metadata,
            Length = length,
            Received = 0,
            State = Receiving,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = expiresAt,
        };
}
