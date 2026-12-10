using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Storage.Access;
using Orvano.Modules.Storage.Blobs;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Cleanup;
using Orvano.Modules.Storage.Files;
using Orvano.Modules.Storage.Persistence;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Changes = Orvano.Modules.Storage.Files.FileEndpoints.Changes;

namespace Orvano.Modules.Storage.Uploads;

/// <summary>
/// Resumable uploads over tus 1.0.0 (spec 0045): five definitions, each mapped twice like the file endpoints, as
/// <c>client</c> endpoints under <c>/v1/storage/{bucket}/uploads</c> (guests reach them only to be refused, scope
/// <c>storage.write</c>) and as <c>management</c> twins under <c>/v1/storage/buckets/{bucket}/uploads</c> (developer,
/// viewer for the read, agents with <c>storage.write</c>). The tus four carry <see cref="EndpointConventions.Tus{TBuilder}"/>.
/// </summary>
internal static partial class UploadEndpoints
{
    private const string AnyType = "*/*";

    internal sealed record Definition(string Name, string Method, string Pattern, Delegate Handler, bool Change, string Summary, ErrorDefinition[] Errors,
        Action<RouteHandlerBuilder>? Configure = null);

    private static readonly ErrorDefinition[] Base = [ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound];

    /// <summary>The definitions, in the order they map. <paramref name="maxChunkBody"/> is the largest body Kestrel lets an append stream.</summary>
    public static IReadOnlyList<Definition> Definitions(long maxChunkBody) =>
    [
        new("create", "POST", "", CreateAsync, true,
            "Create a resumable upload (tus 1.0.0 creation): Upload-Length is the file's size, Upload-Metadata its name, type, metadata and owner. Then send its bytes with append.",
            [.. Base, StorageErrors.BucketNotFound, StorageErrors.TusVersionUnsupported, StorageErrors.UploadInvalid, StorageErrors.PermissionDenied,
                StorageErrors.FileTooLarge, StorageErrors.MimeTypeNotAllowed, StorageErrors.UploadLimitReached, StorageErrors.Unavailable],
            b => b.Tus().IgnoresIdempotencyKey()),
        new("head", "HEAD", "/{upload_id}", HeadAsync, false,
            "Ask how many bytes of a resumable upload are stored (tus 1.0.0): Upload-Offset, Upload-Length and Upload-Expires, and Orvano-File-Id once it is a file.",
            [.. Base, StorageErrors.TusVersionUnsupported, StorageErrors.UploadNotFound],
            b => b.Tus()),
        new("append", "PATCH", "/{upload_id}", UploadAppend.AppendAsync, true,
            "Send the next chunk of a resumable upload (tus 1.0.0): the raw bytes as application/offset+octet-stream, starting at Upload-Offset. The chunk that brings it to its length makes the file.",
            [.. Base, StorageErrors.BucketNotFound, StorageErrors.TusVersionUnsupported, StorageErrors.UploadMediaType, StorageErrors.UploadInvalid,
                StorageErrors.UploadNotFound, StorageErrors.PermissionDenied, StorageErrors.FileTooLarge, StorageErrors.MimeTypeNotAllowed,
                StorageErrors.UploadOffsetMismatch, StorageErrors.UploadFinished, StorageErrors.UploadBusy, StorageErrors.Unavailable],
            b => b.Tus().IgnoresIdempotencyKey().Accepts<Stream>(TusHeaders.ChunkMediaType, AnyType).WithStreamedBody(maxChunkBody)),
        new("cancel", "DELETE", "/{upload_id}", CancelAsync, true,
            "Cancel an unfinished resumable upload (tus 1.0.0 termination): its bytes are deleted.",
            [.. Base, StorageErrors.TusVersionUnsupported, StorageErrors.UploadNotFound, StorageErrors.UploadFinished, StorageErrors.UploadBusy],
            b => b.Tus().IgnoresIdempotencyKey()),
        new("get", "GET", "/{upload_id}", GetAsync, false,
            "Get a resumable upload as JSON: its offset, length and expiry, and the file it became once every byte arrived.",
            [.. Base, StorageErrors.UploadNotFound]),
    ];

    /// <summary>Maps the <c>client</c> endpoints under <c>/v1/storage/{bucket}/uploads</c>.</summary>
    public static void MapClient(RouteGroupBuilder v1, long maxChunkBody)
    {
        var uploads = v1.MapGroup("/storage/{bucket}/uploads").WithSurface(ApiSurface.Client).AllowsGuests().RequiresProject();
        foreach (var definition in Definitions(maxChunkBody))
        {
            Map(uploads, definition, "upload.", definition.Errors).RequiresScope(ApiScopes.StorageWrite);
        }
    }

    /// <summary>Maps the <c>management</c> twins under <c>/v1/storage/buckets/{bucket}/uploads</c>.</summary>
    public static void MapManagement(RouteGroupBuilder buckets, long maxChunkBody)
    {
        var uploads = buckets.MapGroup("/{bucket}/uploads");
        foreach (var definition in Definitions(maxChunkBody))
        {
            var mutating = definition.Method is "POST" or "PATCH" or "DELETE";
            Map(uploads, definition, "bucket_upload.", mutating ? [.. definition.Errors, AccessErrors.CsrfFailed] : definition.Errors)
                .RequiresRole(definition.Name == "get" ? ApiRole.Viewer : ApiRole.Developer)
                .AllowsAgents(ApiScopes.StorageWrite);
        }
    }

    private static RouteHandlerBuilder Map(RouteGroupBuilder group, Definition definition, string prefix, ErrorDefinition[] errors)
    {
        var builder = group.MapMethods(definition.Pattern, [definition.Method], definition.Handler)
            .WithName(prefix + definition.Name)
            .WithSummary(definition.Summary)
            .WithErrors(errors);
        definition.Configure?.Invoke(builder);
        return builder;
    }

    /// <summary>The <c>412</c> of AC-1, with the versions the server speaks.</summary>
    internal static ProblemResult VersionRefused() =>
        StorageErrors.TusVersionUnsupported.Problem("Send Tus-Resumable: 1.0.0; it is the one tus version Orvano speaks.")
            .WithHeader(ApiHeaders.TusVersion, ApiHeaders.TusProtocolVersion);

    internal static ProblemResult NotFound(string uploadId) =>
        StorageErrors.UploadNotFound.Problem($"No upload '{uploadId}' of yours is open in this bucket. Start a new upload.");

    internal static ProblemResult Invalid(string detail) => StorageErrors.UploadInvalid.Problem(detail);

    /// <summary>The <c>409</c> of AC-9 for a finished upload, with its length as the offset and its file.</summary>
    internal static ProblemResult Finished(UploadRecord upload) =>
        StorageErrors.UploadFinished.Problem("Every byte of this upload arrived and it is a file now (Orvano-File-Id).")
            .WithHeader(ApiHeaders.UploadOffset, TusHeaders.Size(upload.Length))
            .WithHeader(ApiHeaders.FileId, upload.FileId?.ToString() ?? "");

    /// <summary>The smallest limit on one file of the bucket for a resumable upload (AC-4) and where it comes from.</summary>
    internal static (long Limit, string Source) FileLimit(BucketRecord bucket, StorageOptions settings) =>
        bucket.MaxFileSize <= settings.MaxFileSize
            ? (bucket.MaxFileSize, $"the bucket's max_file_size ({bucket.Name})")
            : (settings.MaxFileSize, "the setting Storage:MaxFileSize");

    internal static ProblemResult TooLarge(long limit, string source) =>
        StorageErrors.FileTooLarge.Problem($"The file is over {limit} bytes, the limit set by {source}.");

    private static async Task<Results<Created<ResumableUpload>, ProblemResult>> CreateAsync(
        [FromRoute(Name = "bucket")] string bucketName,
        HttpContext context,
        [FromServices] Changes changes,
        [FromServices] NpgsqlDataSource database,
        [FromServices] ILogger<StorageMetrics> logger,
        CancellationToken cancellationToken)
    {
        var request = context.Request;
        if (!TusHeaders.HasVersion(request))
        {
            return VersionRefused();
        }

        // AC-3: the header shapes.
        if (request.Headers.ContainsKey("Upload-Defer-Length"))
        {
            return Invalid("Upload-Defer-Length is not supported; send Upload-Length with the file's size.");
        }

        if (TusHeaders.HasBody(request))
        {
            return Invalid("A create carries no body; send the bytes with append (PATCH) after it.");
        }

        if (!TusHeaders.TryParseSize(request.Headers[ApiHeaders.UploadLength], out var length))
        {
            return Invalid("Upload-Length is required: the file's size in bytes, 1 to 19 digits with no sign or leading zero.");
        }

        if (!TusHeaders.TryParseMetadata(request.Headers[ApiHeaders.UploadMetadata], out var sent, out var reason))
        {
            return Invalid(reason!);
        }

        var db = changes.Db;
        var caller = changes.Caller;
        BucketRecord? bucket;
        await using (var transaction = await StorageSql.BeginAsync(db, changes.Callers, cancellationToken).ConfigureAwait(false))
        {
            bucket = await BucketEndpoints.FindAsync(db, bucketName, tracked: false, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        // AC-5: the access order of the one request upload, with guests refused.
        if (bucket is null || !StorageAccess.CanSee(caller, bucket))
        {
            return BucketEndpoints.NotFound(bucketName);
        }

        if (caller.Kind == CallerKind.Guest || UploadCreator.Of(changes.Tenant) is not { } creator)
        {
            return FileLookup.Denied("A resumable upload needs a caller it can be bound to (a user, a key, an agent or a member); a guest uploads in one request.");
        }

        if (!StorageAccess.CanEver(caller, bucket, PermissionAction.Create))
        {
            return FileLookup.Denied($"You may not upload files to the bucket '{bucket.Name}'.");
        }

        var errors = new List<FieldError>();
        var name = "";
        if (FileNames.Check(TusHeaders.First(sent, "name", "filename"), "name", out var normalized) is { } nameError)
        {
            errors.Add(nameError with { In = "header" });
        }
        else
        {
            name = normalized;
        }

        var metadata = MetadataRules.Empty;
        if (TusHeaders.First(sent, "metadata") is { } metadataText && MetadataRules.CheckText(metadataText, out metadata) is { } metadataError)
        {
            errors.Add(metadataError with { In = "header" });
        }

        UserId? owner = null;
        if (TusHeaders.First(sent, "owner_id") is { } ownerText)
        {
            if (UserId.TryParse(ownerText, null, out var parsed))
            {
                owner = parsed;
            }
            else
            {
                errors.Add(new FieldError("header", "owner_id", "invalid_format", "owner_id is an app user's ID, starting with usr_."));
            }
        }

        if (errors.Count > 0)
        {
            changes.Metrics.Resumable("refused");
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        if (FileEndpoints.OwnerFor(caller, owner) is not { } finalOwner)
        {
            return FileLookup.Denied("Under rules a file is owned by the user who uploads it, or by no one for an agent; owner_id may only name yourself.");
        }

        owner = finalOwner.Owner;
        if (!StorageAccess.CanCreate(caller, bucket, owner?.Value))
        {
            return FileLookup.Denied($"You may not upload files to the bucket '{bucket.Name}'.");
        }

        // AC-4: the declared size and type.
        var settings = changes.Settings;
        var (limit, source) = FileLimit(bucket, settings);
        if (length > limit)
        {
            changes.Metrics.Resumable("refused");
            return TooLarge(limit, source);
        }

        var declared = MimeTypes.Declared(TusHeaders.First(sent, "filetype", "type"));
        if (declared is not null && declared != MimeTypes.OctetStream && !MimeTypes.IsAllowed(declared, bucket.AllowedMimeTypes))
        {
            changes.Metrics.Resumable("refused");
            return StorageErrors.MimeTypeNotAllowed.Problem(
                $"The file's declared type is {declared}, which the bucket {bucket.Name} does not allow ({string.Join(", ", bucket.AllowedMimeTypes)}).");
        }

        var projectId = changes.ProjectId;
        var now = changes.Time.GetUtcNow();
        var id = UploadId.New();
        var expiresAt = UploadStore.ExpiryOf(now, now, settings.Uploads);
        var key = new UploadKey(projectId, bucket.Id, id);
        var upload = UploadRecord.Create(id, projectId, bucket.Id, creator.Type, creator.Id, name, declared, owner, metadata, length, now, expiresAt);
        Guid? lease;
        await using (var transaction = await StorageSql.BeginAsync(db, changes.Callers, cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = StorageSql.Raw(db, transaction);
            var held = await FileEndpoints.HoldAsync(changes, connection, raw, bucket, cancellationToken).ConfigureAwait(false);
            if (held.Problem is { } gone)
            {
                return gone;
            }

            // AC-14: the caps, counted under the project's upload lock.
            await StorageSql.LockUploadsAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
            var (mine, all, pending) = await UploadStore.CountOpenAsync(connection, raw, projectId, creator, now, cancellationToken).ConfigureAwait(false);
            var caps = settings.Uploads;
            var capped = mine >= caps.MaxPerCaller ? $"You already have {mine} unfinished uploads in this project, the most Storage:Uploads:MaxPerCaller allows."
                : all >= caps.MaxPerProject ? $"The project already has {all} unfinished uploads, the most Storage:Uploads:MaxPerProject allows."
                : pending + length > caps.MaxPendingBytesPerProject ? $"The project's unfinished uploads would declare more than {caps.MaxPendingBytesPerProject} bytes, the most Storage:Uploads:MaxPendingBytesPerProject allows."
                : null;
            if (capped is not null)
            {
                changes.Metrics.Resumable("refused");
                return StorageErrors.UploadLimitReached.Problem(capped);
            }

            // Spec 0043, AC-6: decide again on the locked bucket row.
            if (!StorageAccess.CanCreate(caller, held.Bucket!, owner?.Value))
            {
                return FileLookup.Denied($"You may not upload files to the bucket '{bucket.Name}'.");
            }

            if (changes.DryRun.Active)
            {
                changes.DryRun.RecordFile(key.Path, "create");
            }

            db.Uploads.Add(upload);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            // A zero length upload is finished by this request at once, so it holds the lease from its first moment.
            lease = length == 0 && !changes.DryRun.Active ? Guid.NewGuid() : null;
            if (lease is { } claimed)
            {
                var (idValue, until) = (id.Value, now + UploadStore.LeaseLifetime);
                await db.Database.ExecuteSqlAsync($"UPDATE storage.uploads SET lease_id = {claimed}, lease_until = {until} WHERE id = {idValue}",
                    cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            db.ChangeTracker.Clear();
        }

        if (!changes.DryRun.Active)
        {
            changes.Metrics.Resumable("created");
        }

        var location = $"{(request.PathBase + request.Path).Value!.TrimEnd('/')}/{id}";
        if (lease is not { } finishLease)
        {
            SetProgress(context.Response, upload, expiresAt);
            return ApiResults.Created(location, ResumableUpload.From(upload, bucket, null));
        }

        // AC-3: Upload-Length 0 finishes at once (AC-8).
        var finished = await UploadFinish.RunAsync(context, changes, database, logger, upload, bucket, finishLease, cancellationToken).ConfigureAwait(false);
        if (finished.Problem is { } refused)
        {
            return refused;
        }

        context.Response.Headers[ApiHeaders.UploadOffset] = "0";
        context.Response.Headers[ApiHeaders.UploadExpires] = TusHeaders.Expires(finished.Upload!.ExpiresAt);
        context.Response.Headers[ApiHeaders.FileId] = finished.File!.Id.ToString();
        return ApiResults.Created(location, ResumableUpload.From(finished.Upload, finished.Bucket!, StoredFile.From(finished.File, finished.Bucket!)));
    }

    private static async Task<Results<Ok, ProblemResult>> HeadAsync(
        [FromRoute(Name = "bucket")] string bucketName,
        [FromRoute(Name = "upload_id")] string uploadId,
        HttpContext context,
        [FromServices] Changes changes,
        CancellationToken cancellationToken)
    {
        if (!TusHeaders.HasVersion(context.Request))
        {
            return VersionRefused();
        }

        var found = await FindAsync(changes, bucketName, uploadId, cancellationToken).ConfigureAwait(false);
        if (found is not var (upload, _))
        {
            return NotFound(uploadId);
        }

        var headers = context.Response.Headers;
        SetProgress(context.Response, upload, upload.ExpiresAt);
        headers[ApiHeaders.UploadLength] = TusHeaders.Size(upload.Length);
        headers.CacheControl = "no-store";
        if (upload.FileId is { } fileId)
        {
            headers[ApiHeaders.FileId] = fileId.ToString();
        }

        return TypedResults.Ok();
    }

    private static async Task<Results<Ok<ResumableUpload>, ProblemResult>> GetAsync(
        [FromRoute(Name = "bucket")] string bucketName,
        [FromRoute(Name = "upload_id")] string uploadId,
        [FromServices] Changes changes,
        CancellationToken cancellationToken)
    {
        var db = changes.Db;
        await using var transaction = await StorageSql.BeginAsync(db, changes.Callers, cancellationToken).ConfigureAwait(false);
        var found = await UploadStore.FindAsync(db, changes.ProjectId, bucketName, uploadId, UploadCreator.Of(changes.Tenant), changes.Time.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);
        if (found is not var (upload, bucket))
        {
            return NotFound(uploadId);
        }

        // AC-9: the creator sees the file it made, whatever the read rule says; null when it was deleted since.
        StoredFile? file = null;
        if (upload.FileId is { } fileId
            && await FileLookup.FindFileAsync(db, bucket.Id, fileId, forUpdate: false, cancellationToken).ConfigureAwait(false) is { } record)
        {
            file = StoredFile.From(record, bucket);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(ResumableUpload.From(upload, bucket, file));
    }

    private static async Task<Results<NoContent, ProblemResult>> CancelAsync(
        [FromRoute(Name = "bucket")] string bucketName,
        [FromRoute(Name = "upload_id")] string uploadId,
        HttpContext context,
        [FromServices] Changes changes,
        CancellationToken cancellationToken)
    {
        if (!TusHeaders.HasVersion(context.Request))
        {
            return VersionRefused();
        }

        var db = changes.Db;
        var now = changes.Time.GetUtcNow();
        await using var transaction = await StorageSql.BeginAsync(db, changes.Callers, cancellationToken).ConfigureAwait(false);
        var found = await UploadStore.FindAsync(db, changes.ProjectId, bucketName, uploadId, UploadCreator.Of(changes.Tenant), now, cancellationToken).ConfigureAwait(false);
        if (found is not var (seen, _))
        {
            return NotFound(uploadId);
        }

        var upload = await UploadStore.LockAsync(db, seen.Id, cancellationToken).ConfigureAwait(false);
        if (upload is null)
        {
            return NotFound(uploadId);
        }

        if (upload.IsFinished)
        {
            return Finished(upload);
        }

        // AC-13: an append is writing it.
        if (upload.LeaseId is not null && upload.LeaseUntil > now)
        {
            return Busy();
        }

        var (connection, raw) = StorageSql.Raw(db, transaction);
        var key = new UploadKey(upload.ProjectId, upload.BucketId, upload.Id);
        if (changes.DryRun.Active)
        {
            changes.DryRun.RecordFile(key.Path, "delete");
        }

        var idValue = upload.Id.Value;
        await db.Database.ExecuteSqlAsync(
            $"DELETE FROM storage.uploads WHERE id = {idValue}", cancellationToken).ConfigureAwait(false);
        await QueueDeleteAsync(changes, connection, raw, key, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!changes.DryRun.Active)
        {
            changes.Metrics.Resumable("cancelled");
        }

        return ApiResults.NoContent();
    }

    /// <summary>The <c>423</c> of AC-11.</summary>
    internal static ProblemResult Busy() =>
        StorageErrors.UploadBusy.Problem("Another request is writing to this upload. Wait, ask HEAD for the offset, and continue from there.")
            .WithHeader(ApiHeaders.RetryAfter, "1");

    /// <summary>Finds the caller's upload in a short transaction (AC-6).</summary>
    internal static async Task<(UploadRecord Upload, BucketRecord Bucket)?> FindAsync(Changes changes, string bucketName, string uploadId, CancellationToken cancellationToken)
    {
        var db = changes.Db;
        await using var transaction = await StorageSql.BeginAsync(db, changes.Callers, cancellationToken).ConfigureAwait(false);
        var found = await UploadStore.FindAsync(db, changes.ProjectId, bucketName, uploadId, UploadCreator.Of(changes.Tenant), changes.Time.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return found;
    }

    /// <summary>Sets <c>Upload-Offset</c> and <c>Upload-Expires</c> for an upload's current state.</summary>
    internal static void SetProgress(HttpResponse response, UploadRecord upload, DateTimeOffset expiresAt)
    {
        response.Headers[ApiHeaders.UploadOffset] = TusHeaders.Size(ResumableUpload.OffsetOf(upload));
        response.Headers[ApiHeaders.UploadExpires] = TusHeaders.Expires(expiresAt);
    }

    /// <summary>Queues the delete of an upload's partial blob in the caller's transaction (AC-13).</summary>
    internal static Task QueueDeleteAsync(Changes changes, NpgsqlConnection connection, NpgsqlTransaction transaction, UploadKey key, CancellationToken cancellationToken) =>
        changes.Queue.EnqueueAsync(connection, transaction, StorageJobs.DeleteBlobs, DeleteBlobs.Upload(key.ProjectId, key.BucketId, key.UploadId),
            new EnqueueOptions { DedupeKey = $"storage.delete_blobs:{key.UploadId.Value:N}", OrganizationId = changes.Organization, ProjectId = key.ProjectId },
            cancellationToken);
}
