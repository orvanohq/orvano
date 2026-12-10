using System.Text.Json.Nodes;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Files;

/// <summary>
/// A file row (spec 0041, "Data model"): what Orvano knows about a file. The bytes live in the blob store under
/// <see cref="BlobId"/>, a fresh ID for every write, so a file's name never reaches the disk.
/// </summary>
internal sealed class FileRecord
{
    private FileRecord()
    {
    }

    public FileId Id { get; private set; }

    public ProjectId ProjectId { get; private set; }

    public BucketId BucketId { get; private set; }

    public string Name { get; private set; } = "";

    public long Size { get; private set; }

    public string MimeType { get; private set; } = "";

    public byte[] Sha256 { get; private set; } = [];

    public UserId? OwnerId { get; private set; }

    /// <summary>The caller's JSON object, as text (a <c>jsonb</c> column).</summary>
    public string Metadata { get; private set; } = "{}";

    public Guid BlobId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static FileRecord Create(ProjectId projectId, BucketId bucketId, string name, StoredBytes bytes, UserId? ownerId, string metadata, DateTimeOffset now) =>
        new()
        {
            Id = FileId.New(),
            ProjectId = projectId,
            BucketId = bucketId,
            Name = name,
            Size = bytes.Size,
            MimeType = bytes.MimeType,
            Sha256 = bytes.Sha256,
            OwnerId = ownerId,
            Metadata = metadata,
            BlobId = bytes.BlobId,
            CreatedAt = now,
            UpdatedAt = now,
        };

    /// <summary>Applies a rename, new metadata or a new owner, and answers the names of the fields that changed.</summary>
    public IReadOnlyList<string> Change(string? name, string? metadata, bool setOwner, UserId? ownerId, DateTimeOffset now)
    {
        var changed = new List<string>();
        if (name is not null && !string.Equals(name, Name, StringComparison.Ordinal))
        {
            Name = name;
            changed.Add("name");
        }

        if (metadata is not null && !MetadataRules.SameJson(metadata, Metadata))
        {
            Metadata = metadata;
            changed.Add("metadata");
        }

        if (setOwner && ownerId != OwnerId)
        {
            OwnerId = ownerId;
            changed.Add("owner_id");
        }

        if (changed.Count > 0)
        {
            UpdatedAt = now;
        }

        return changed;
    }

    /// <summary>Points the row at new bytes (a replace) and answers the old blob ID.</summary>
    public Guid ReplaceContent(StoredBytes bytes, DateTimeOffset now)
    {
        var old = BlobId;
        BlobId = bytes.BlobId;
        Size = bytes.Size;
        MimeType = bytes.MimeType;
        Sha256 = bytes.Sha256;
        UpdatedAt = now;
        return old;
    }

    /// <summary>The fields an audit diff shows (never the blob ID, which is internal).</summary>
    public IReadOnlyList<(string Name, object? Value)> Fields() =>
    [
        ("name", Name), ("size", Size), ("mime_type", MimeType), ("sha256", Convert.ToHexStringLower(Sha256)),
        ("owner_id", OwnerId?.ToString()), ("metadata", JsonNode.Parse(Metadata)),
    ];
}

/// <summary>Bytes the blob store holds for a file: where, how many, what type, and their SHA-256.</summary>
internal sealed record StoredBytes(Guid BlobId, long Size, string MimeType, byte[] Sha256);
