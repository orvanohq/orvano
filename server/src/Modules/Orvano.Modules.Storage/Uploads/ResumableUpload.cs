using Orvano.Contracts;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Files;
using Orvano.Wire;
using Orvano.Wire.Ids;
using Changes = Orvano.Modules.Storage.Files.FileEndpoints.Changes;

namespace Orvano.Modules.Storage.Uploads;

/// <summary>A resumable upload (tus 1.0.0): how far it got, when it expires, and the file it became once every byte arrived.</summary>
/// <param name="Id">The upload.</param>
/// <param name="Bucket">The name of its bucket.</param>
/// <param name="BucketId">Its bucket.</param>
/// <param name="Name">The name its file gets.</param>
/// <param name="Length">The file's total size in bytes.</param>
/// <param name="Offset">The bytes stored so far; equal to length only once the upload is a file.</param>
/// <param name="ExpiresAt">When it expires unless more bytes arrive (or, once finished, when it is forgotten).</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="File">The file it became, or null while bytes are missing (or when that file was deleted since).</param>
internal sealed record ResumableUpload(
    UploadId Id, string Bucket, BucketId BucketId, string Name, long Length, long Offset, DateTimeOffset ExpiresAt, DateTimeOffset CreatedAt, StoredFile? File)
{
    public static ResumableUpload From(UploadRecord upload, BucketRecord bucket, StoredFile? file) =>
        new(upload.Id, bucket.Name, bucket.Id, upload.Name, upload.Length, OffsetOf(upload), upload.ExpiresAt, upload.CreatedAt, file);

    /// <summary>The offset a client sees: the length once finished, else what was stored and recorded.</summary>
    public static long OffsetOf(UploadRecord upload) => upload.IsFinished ? upload.Length : upload.Received;
}

/// <summary>
/// Who an upload is bound to (spec 0045, AC-6): the request's actor type and ID from the tenant context, never from the
/// request's text. A guest, or any caller with no actor ID, has none.
/// </summary>
internal readonly record struct UploadCreator(string Type, Guid Id)
{
    /// <summary>The request's creator, or null for a guest, who has no actor to bind an upload to.</summary>
    public static UploadCreator? Of(Changes changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        return changes.Caller.Kind == CallerKind.Guest ? null : Of(changes.Tenant);
    }

    private static UploadCreator? Of(ITenantContext tenant)
    {
        var actor = tenant.Actor;
        return actor.Type is ActorType.User or ActorType.ApiKey or ActorType.Agent or ActorType.Account or ActorType.Function && actor.Id is { } id
            ? new UploadCreator(actor.Type.ToName(), id)
            : null;
    }
}
