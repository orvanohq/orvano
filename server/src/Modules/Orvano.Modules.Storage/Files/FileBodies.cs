using System.Text.Json;
using System.Text.Json.Serialization;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Modules.Storage.Buckets;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Files;

/// <summary>A file's own JSON: an object with any keys, at most 8 KiB, nested at most 32 deep.</summary>
[FreeFormObject]
[JsonConverter(typeof(FileMetadataConverter))]
internal sealed class FileMetadata(JsonElement value)
{
    /// <summary>The JSON object.</summary>
    public JsonElement Value { get; } = value;
}

/// <summary>Writes <see cref="FileMetadata"/> as its object, and reads only a JSON object into one.</summary>
internal sealed class FileMetadataConverter : JsonConverter<FileMetadata>
{
    public override FileMetadata Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = JsonElement.ParseValue(ref reader);
        return value.ValueKind == JsonValueKind.Object ? new FileMetadata(value) : throw new JsonException("metadata is a JSON object.");
    }

    public override void Write(Utf8JsonWriter writer, FileMetadata value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        value.Value.WriteTo(writer);
    }
}

/// <summary>A stored file: what Orvano knows about it. Its bytes come from the download operation.</summary>
/// <param name="Id">The file.</param>
/// <param name="Bucket">The name of its bucket.</param>
/// <param name="BucketId">Its bucket.</param>
/// <param name="Name">Its name: free text of 1 to 1,024 bytes; / separates folders for people and prefix listing. Not unique.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="MimeType">Its type: read from its first bytes when Orvano knows the format, else the type it was uploaded with.</param>
/// <param name="Sha256">The SHA-256 of its bytes, in lowercase hex.</param>
/// <param name="OwnerId">The app user it belongs to, or null.</param>
/// <param name="Metadata">Your own JSON object; {} when none.</param>
/// <param name="CreatedAt">When it was uploaded.</param>
/// <param name="UpdatedAt">When its name, metadata, owner or bytes last changed.</param>
internal sealed record StoredFile(
    FileId Id, string Bucket, BucketId BucketId, string Name, long Size, string MimeType, string Sha256, UserId? OwnerId, FileMetadata Metadata,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static StoredFile From(FileRecord file, BucketRecord bucket)
    {
        using var metadata = JsonDocument.Parse(file.Metadata);
        return new(file.Id, bucket.Name, bucket.Id, file.Name, file.Size, file.MimeType, Convert.ToHexStringLower(file.Sha256), file.OwnerId,
            new FileMetadata(metadata.RootElement.Clone()), file.CreatedAt, file.UpdatedAt);
    }

    /// <summary>The same file as event payloads carry it.</summary>
    public StoredFileEvent ToEvent() =>
        new(Id, Bucket, BucketId, Name, Size, MimeType, Sha256, OwnerId, Metadata.Value, CreatedAt, UpdatedAt);
}

/// <summary>A change to a file's name, metadata or owner. Fields left out stay. Replace its bytes with the replace operation.</summary>
internal sealed class UpdateFileRequest
{
    /// <summary>A new name, by the same rules as an upload's.</summary>
    public Optional<string?> Name { get; init; }

    /// <summary>New metadata, replacing the whole object; null stores {}.</summary>
    public Optional<FileMetadata?> Metadata { get; init; }

    /// <summary>A new owner (an app user's usr_ ID, never looked up), or null to clear it.</summary>
    public Optional<UserId?> OwnerId { get; init; }
}

/// <summary>
/// The upload body: <c>multipart/form-data</c> with one <c>file</c> part and optional <c>name</c>, <c>metadata</c> and
/// <c>owner_id</c> parts. Only the contract reads this type; the handler streams the body itself.
/// </summary>
internal sealed class UploadFileForm
{
    /// <summary>The bytes. The part's filename is the default name and its Content-Type the declared type.</summary>
    public required Stream File { get; init; }

    /// <summary>The file's name, when it should differ from the file part's filename.</summary>
    public string? Name { get; init; }

    /// <summary>Your own JSON object, at most 8 KiB.</summary>
    public FileMetadata? Metadata { get; init; }

    /// <summary>The app user the file belongs to (a usr_ ID).</summary>
    public UserId? OwnerId { get; init; }
}

/// <summary>The replace body: <c>multipart/form-data</c> with only the <c>file</c> part.</summary>
internal sealed class ReplaceFileForm
{
    /// <summary>The new bytes. The part's Content-Type is the declared type; the name stays.</summary>
    public required Stream File { get; init; }
}
