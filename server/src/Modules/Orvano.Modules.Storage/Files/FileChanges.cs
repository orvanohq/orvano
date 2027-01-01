using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Storage.Access;
using Orvano.Modules.Storage.Blobs;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Cleanup;
using Orvano.Modules.Storage.Persistence;
using Orvano.Modules.Storage.Uploads;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Files;

/// <summary>
/// The four changes to files (spec 0041, AC-7, AC-13, AC-14): upload, replace, update and delete, each under the bucket's
/// rules (spec 0043, AC-5 to AC-7). A file the caller may not read answers <c>storage.file_not_found</c>; one it may read
/// but not change answers <c>storage.permission_denied</c>.
/// </summary>
internal static partial class FileEndpoints
{
    /// <summary>The services every change handler needs, bound from the request's scope.</summary>
    internal sealed class Changes(
        StorageDbContext db,
        ICallerDatabase callers,
        ITenantContext tenant,
        IProjectDirectory projects,
        IBlobStore blobs,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IJobQueue queue,
        IdempotencyClaim idempotency,
        IDryRunContext dryRun,
        IOptions<StorageOptions> options,
        StorageMetrics metrics,
        TimeProvider time,
        IHttpContextAccessor http)
    {
        public StorageDbContext Db { get; } = db;

        public PermissionCaller Caller => Callers.Caller;

        public ICallerDatabase Callers { get; } = callers;

        public ITenantContext Tenant { get; } = tenant;

        public IProjectDirectory Projects { get; } = projects;

        public IBlobStore Blobs { get; } = blobs;

        public IOutboxWriter Outbox { get; } = outbox;

        public IAuditWriter Audit { get; } = audit;

        public IJobQueue Queue { get; } = queue;

        public IdempotencyClaim Idempotency { get; } = idempotency;

        public IDryRunContext DryRun { get; } = dryRun;

        public StorageOptions Settings { get; } = options.Value;

        public StorageMetrics Metrics { get; } = metrics;

        public TimeProvider Time { get; } = time;

        public ProjectId ProjectId => Callers.Project;

        /// <summary>A guest writes as the actor <c>anonymous</c>, and has no caller set (spec 0032, AC-18; spec 0043, AC-6).</summary>
        public bool Anonymous => Caller.Kind == CallerKind.Guest;

        /// <summary>The project's organization: the caller's, or for a guest the one the project stage found.</summary>
        public OrganizationId? Organization => Tenant.OrganizationId ?? http.HttpContext?.Features.Get<AnonymousProject>()?.OrganizationId;

        /// <summary>Writes one file event in the change's transaction, as the guest when the caller is one.</summary>
        public Task WriteEventAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, EventDefinition<T> definition, ProjectId projectId, string resource, T payload,
            DateTimeOffset now, CancellationToken cancellationToken) =>
            Outbox.WriteManyAsync(connection, transaction, definition, Organization, projectId, [(resource, payload)], now, Anonymous, cancellationToken);
    }

    private static async Task<Results<Created<StoredFile>, ProblemResult>> UploadAsync(
        [FromRoute(Name = "bucket")] string bucketName,
        HttpContext context,
        [FromServices] Changes changes,
        CancellationToken cancellationToken)
    {
        var db = changes.Db;
        BucketRecord? bucket;
        await using (var transaction = await StorageSql.BeginAsync(db, changes.Callers, cancellationToken).ConfigureAwait(false))
        {
            bucket = await BucketEndpoints.FindAsync(db, bucketName, tracked: false, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (bucket is null || !StorageAccess.CanSee(changes.Caller, bucket))
        {
            return BucketEndpoints.NotFound(bucketName);
        }

        // Spec 0043, AC-5: refused before a byte of the body is read when the rules can never let this caller upload.
        if (!StorageAccess.CanEver(changes.Caller, bucket, PermissionAction.Create))
        {
            return FileLookup.Denied($"You may not upload files to the bucket '{bucket.Name}'.");
        }

        var parts = await ReceiveAsync(context, changes, bucket, fileOnly: false, cancellationToken).ConfigureAwait(false);
        var staged = parts.Blob;
        var orphan = false;
        BlobKey? key = null;
        try
        {
            var errors = new List<FieldError>();
            if (FileNames.Check(parts.Name ?? parts.FileName, "name", out var name) is { } nameError)
            {
                errors.Add(nameError);
            }

            var metadata = MetadataRules.Empty;
            if (parts.Metadata is { } text && MetadataRules.CheckText(text, out metadata) is { } metadataError)
            {
                errors.Add(metadataError);
            }

            UserId? owner = null;
            if (parts.OwnerId is { } ownerText)
            {
                if (UserId.TryParse(ownerText, null, out var parsed))
                {
                    owner = parsed;
                }
                else
                {
                    errors.Add(new FieldError("body", "owner_id", "invalid_format", "owner_id is an app user's ID, starting with usr_."));
                }
            }

            if (errors.Count > 0)
            {
                changes.Metrics.Upload("invalid");
                return PlatformErrors.ValidationFailed.Problem([.. errors]);
            }

            if (OwnerFor(changes.Caller, owner) is not { } finalOwner)
            {
                return FileLookup.Denied("Under rules a file is owned by the user who uploads it, or by no one for a guest; owner_id may only name yourself.");
            }

            owner = finalOwner.Owner;
            if (!StorageAccess.CanCreate(changes.Caller, bucket, owner?.Value))
            {
                return FileLookup.Denied($"You may not upload files to the bucket '{bucket.Name}'.");
            }

            var mimeType = CheckType(changes, bucket, parts);
            var projectId = changes.ProjectId;
            key = new BlobKey(projectId, bucket.Id, Guid.CreateVersion7());
            await PlaceAsync(changes, staged, key.Value, cancellationToken).ConfigureAwait(false);
            orphan = !changes.DryRun.Active;

            var now = changes.Time.GetUtcNow();
            var file = FileRecord.Create(projectId, bucket.Id, name, new StoredBytes(key.Value.BlobId, staged.Size, mimeType, staged.Sha256), owner, metadata, now);
            await using var transaction = await StorageSql.BeginAsync(db, changes.Callers, cancellationToken).ConfigureAwait(false);
            var (connection, raw) = StorageSql.Raw(db, transaction);
            var held = await HoldAsync(changes, connection, raw, bucket, cancellationToken).ConfigureAwait(false);
            if (held.Problem is { } gone)
            {
                return gone;
            }

            // Spec 0043, AC-6: the rules may have changed while the body streamed; decide again on the locked row.
            if (!StorageAccess.CanCreate(changes.Caller, held.Bucket!, owner?.Value))
            {
                return FileLookup.Denied($"You may not upload files to the bucket '{bucket.Name}'.");
            }

            if (CheckLimits(changes, held.Bucket!, staged.Size, mimeType) is { } over)
            {
                return over;
            }

            db.Files.Add(file);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var body = StoredFile.From(file, bucket);
            await changes.WriteEventAsync(connection, raw, StoredFileCreated.Definition, projectId, bucket.Name,
                new StoredFileCreated(body.ToEvent()), now, cancellationToken).ConfigureAwait(false);
            await changes.Audit.WriteAsync(connection, raw, new AuditEntry(StoredFileCreated.Type, "file", file.Id.ToString(),
                AuditDiff.Of(null, file.Fields()), changes.Organization, projectId, now, changes.Anonymous), cancellationToken).ConfigureAwait(false);
            orphan = false;
            try
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (CommitFailure.ProvesRollback(exception))
            {
                // Any other failed commit may have gone through: the bytes stay, and the sweep removes them if no row names them.
                orphan = true;
                throw;
            }

            changes.Metrics.Upload("created");
            changes.Metrics.Stored(staged.Size);
            var collection = (context.Request.PathBase + context.Request.Path).Value!.TrimEnd('/');
            return ApiResults.Created($"{collection}/{file.Id}", body);
        }
        finally
        {
            await CleanUpAsync(changes, staged, orphan ? key : null).ConfigureAwait(false);
        }
    }

    private static async Task<Results<Ok<StoredFile>, ProblemResult>> ReplaceAsync(
        [FromRoute(Name = "bucket")] string bucketName,
        [FromRoute(Name = "file_id")] string fileId,
        HttpContext context,
        [FromServices] Changes changes,
        CancellationToken cancellationToken)
    {
        var db = changes.Db;
        FileLookup.Found found;
        await using (var transaction = await StorageSql.BeginAsync(db, changes.Callers, cancellationToken).ConfigureAwait(false))
        {
            found = await FileLookup.FindAsync(db, changes.Caller, bucketName, fileId, FileLock.None, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (found.Problem is { } problem)
        {
            return problem;
        }

        var bucket = found.Bucket!;
        if (CheckChange(changes.Caller, bucket, found.File!, fileId, (rules, caller, owner) => rules.CanUpdate(caller, owner, owner)) is { } refused)
        {
            return refused;
        }

        var parts = await ReceiveAsync(context, changes, bucket, fileOnly: true, cancellationToken).ConfigureAwait(false);
        var staged = parts.Blob;
        var orphan = false;
        BlobKey? key = null;
        try
        {
            var mimeType = CheckType(changes, bucket, parts);
            var projectId = changes.ProjectId;
            key = new BlobKey(projectId, bucket.Id, Guid.CreateVersion7());
            await PlaceAsync(changes, staged, key.Value, cancellationToken).ConfigureAwait(false);
            orphan = !changes.DryRun.Active;

            var now = changes.Time.GetUtcNow();
            await using var transaction = await StorageSql.BeginAsync(db, changes.Callers, cancellationToken).ConfigureAwait(false);
            var (connection, raw) = StorageSql.Raw(db, transaction);
            var held = await HoldAsync(changes, connection, raw, bucket, cancellationToken).ConfigureAwait(false);
            if (held.Problem is { } gone)
            {
                return gone;
            }

            var file = await FileLookup.FindFileAsync(db, bucket.Id, found.File!.Id, forUpdate: true, cancellationToken).ConfigureAwait(false);
            if (file is null)
            {
                return FileLookup.FileNotFound(fileId);
            }

            // Spec 0043, AC-6: the rules or the owner may have changed while the body streamed; decide again on the locked rows.
            if (CheckChange(changes.Caller, held.Bucket!, file, fileId, (rules, caller, owner) => rules.CanUpdate(caller, owner, owner)) is { } late)
            {
                return late;
            }

            if (CheckLimits(changes, held.Bucket!, staged.Size, mimeType) is { } over)
            {
                return over;
            }

            var before = file.Fields();
            var oldBlob = file.ReplaceContent(new StoredBytes(key.Value.BlobId, staged.Size, mimeType, staged.Sha256), now);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await QueueBlobDeleteAsync(changes, connection, raw, new BlobKey(projectId, bucket.Id, oldBlob), cancellationToken).ConfigureAwait(false);
            var body = StoredFile.From(file, bucket);
            await changes.WriteEventAsync(connection, raw, StoredFileUpdated.Definition, projectId, bucket.Name,
                new StoredFileUpdated(body.ToEvent(), ContentReplaced: true, OldOwnerId: file.OwnerId), now, cancellationToken).ConfigureAwait(false);
            string[] content = ["size", "mime_type", "sha256"];
            await changes.Audit.WriteAsync(connection, raw, new AuditEntry(StoredFileUpdated.Type, "file", file.Id.ToString(),
                AuditDiff.Of([.. before.Where(f => content.Contains(f.Name))], [.. file.Fields().Where(f => content.Contains(f.Name))]),
                changes.Organization, projectId, now, changes.Anonymous), cancellationToken).ConfigureAwait(false);
            orphan = false;
            try
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (CommitFailure.ProvesRollback(exception))
            {
                // Any other failed commit may have gone through: the bytes stay, and the sweep removes them if no row names them.
                orphan = true;
                throw;
            }

            changes.Metrics.Upload("replaced");
            changes.Metrics.Stored(staged.Size);
            return TypedResults.Ok(body);
        }
        finally
        {
            await CleanUpAsync(changes, staged, orphan ? key : null).ConfigureAwait(false);
        }
    }

    private static async Task<Results<Ok<StoredFile>, ProblemResult>> UpdateAsync(
        [FromRoute(Name = "bucket")] string bucketName,
        [FromRoute(Name = "file_id")] string fileId,
        UpdateFileRequest request,
        [FromServices] Changes changes,
        CancellationToken cancellationToken)
    {
        var errors = new List<FieldError>();
        string? name = null;
        if (request.Name.HasValue)
        {
            if (request.Name.Value is null)
            {
                errors.Add(new FieldError("body", "name", "required", "A file needs a name; leave the field out to keep it."));
            }
            else if (FileNames.Check(request.Name.Value, "name", out var normalized) is { } nameError)
            {
                errors.Add(nameError);
            }
            else
            {
                name = normalized;
            }
        }

        string? metadata = null;
        if (request.Metadata.HasValue)
        {
            if (MetadataRules.CheckElement(request.Metadata.Value?.Value, checkSize: true, out var json) is { } metadataError)
            {
                errors.Add(metadataError);
            }
            else
            {
                metadata = json;
            }
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var db = changes.Db;
        var projectId = changes.ProjectId;
        var now = changes.Time.GetUtcNow();
        await using var transaction = await StorageSql.BeginAsync(db, changes.Callers, cancellationToken).ConfigureAwait(false);
        var (connection, raw) = StorageSql.Raw(db, transaction);
        var found = await FileLookup.FindAsync(db, changes.Caller, bucketName, fileId, FileLock.ForUpdate, cancellationToken).ConfigureAwait(false);
        if (found.Problem is { } problem)
        {
            return problem;
        }

        var (bucket, file) = (found.Bucket!, found.File!);
        var oldOwner = file.OwnerId;
        var newOwner = request.OwnerId.HasValue ? request.OwnerId.Value : oldOwner;
        if (CheckChange(changes.Caller, bucket, file, fileId, (rules, caller, owner) => rules.CanUpdate(caller, owner, newOwner?.Value)) is { } refused)
        {
            return refused;
        }

        var before = file.Fields().ToDictionary(f => f.Name, f => f.Value);
        var changed = file.Change(name, metadata, request.OwnerId.HasValue, newOwner, now);
        if (changed.Count == 0)
        {
            await changes.Idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(StoredFile.From(file, bucket));
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var body = StoredFile.From(file, bucket);
        await changes.WriteEventAsync(connection, raw, StoredFileUpdated.Definition, projectId, bucket.Name,
            new StoredFileUpdated(body.ToEvent(), ContentReplaced: false, OldOwnerId: oldOwner), now, cancellationToken).ConfigureAwait(false);
        await changes.Audit.WriteAsync(connection, raw, new AuditEntry(StoredFileUpdated.Type, "file", file.Id.ToString(),
            AuditDiff.Of([.. changed.Select(field => (field, before[field]))], [.. file.Fields().Where(f => changed.Contains(f.Name))]),
            changes.Organization, projectId, now, changes.Anonymous), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(body);
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "bucket")] string bucketName,
        [FromRoute(Name = "file_id")] string fileId,
        [FromServices] Changes changes,
        CancellationToken cancellationToken)
    {
        var db = changes.Db;
        var projectId = changes.ProjectId;
        var now = changes.Time.GetUtcNow();
        await using var transaction = await StorageSql.BeginAsync(db, changes.Callers, cancellationToken).ConfigureAwait(false);
        var (connection, raw) = StorageSql.Raw(db, transaction);
        var found = await FileLookup.FindAsync(db, changes.Caller, bucketName, fileId, FileLock.ForUpdate, cancellationToken).ConfigureAwait(false);
        if (found.Problem is { } problem)
        {
            return problem;
        }

        var (bucket, file) = (found.Bucket!, found.File!);
        if (CheckChange(changes.Caller, bucket, file, fileId, (rules, caller, owner) => rules.CanDelete(caller, owner)) is { } refused)
        {
            return refused;
        }

        if (changes.DryRun.Active)
        {
            changes.DryRun.RecordFile(new BlobKey(projectId, bucket.Id, file.BlobId).Path, "delete");
        }

        await FileDeletion.DeleteAsync(db, connection, raw, new FileDeletion.Writers(changes.Outbox, changes.Audit, changes.Queue), changes.Organization,
            projectId, bucket, file, now, changes.Anonymous, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ApiResults.NoContent();
    }

    /// <summary>Streams the body into a staged blob under the limit of AC-8; refusals throw their problem.</summary>
    private static async Task<UploadParts> ReceiveAsync(HttpContext context, Changes changes, BucketRecord bucket, bool fileOnly, CancellationToken cancellationToken)
    {
        if (context.Request.Headers.ContainsKey(ApiHeaders.IdempotencyKey) && context.Request.ContentLength is null)
        {
            changes.Metrics.Upload("invalid");
            throw new ApiException(StorageErrors.UploadInvalid,
                "An upload with Idempotency-Key needs a Content-Length, since the key covers the body's length rather than its bytes.");
        }

        var settings = changes.Settings;
        (long Limit, string Source)[] limits =
        [
            (bucket.MaxFileSize, $"the bucket's max_file_size ({bucket.Name})"),
            (settings.MaxUploadSize, "the setting Storage:MaxUploadSize"),
            (settings.MaxFileSize, "the setting Storage:MaxFileSize"),
        ];
        var (limit, source) = limits.MinBy(l => l.Limit);
        try
        {
            UploadReader.CheckLength(context, limit, source);
            return await UploadReader.ReadAsync(context, changes.Blobs, limit, source, fileOnly, cancellationToken).ConfigureAwait(false);
        }
        catch (UploadRefusedException refused)
        {
            changes.Metrics.Upload(refused.Outcome);
            throw refused.Problem;
        }
        catch (BlobStoreUnavailableException exception)
        {
            changes.Metrics.Upload("failed");
            throw new ApiException(StorageErrors.Unavailable, exception.Message);
        }
    }

    /// <summary>The stored type (AC-9), checked against the bucket's allow list.</summary>
    private static string CheckType(Changes changes, BucketRecord bucket, UploadParts parts)
    {
        var mimeType = MimeTypes.Decide(parts.Blob.Head, MimeTypes.Declared(parts.DeclaredType));
        if (!MimeTypes.IsAllowed(mimeType, bucket.AllowedMimeTypes))
        {
            changes.Metrics.Upload("type_refused");
            throw new ApiException(StorageErrors.MimeTypeNotAllowed, TypeRefused(bucket, mimeType));
        }

        return mimeType;
    }

    private static string TypeRefused(BucketRecord bucket, string mimeType) =>
        $"The file's type is {mimeType}, which the bucket {bucket.Name} does not allow ({string.Join(", ", bucket.AllowedMimeTypes)}).";

    /// <summary>
    /// The size and type limits of the locked bucket row (AC-15): they may have changed while the body streamed, as they
    /// may for a resumable upload (spec 0045, AC-8).
    /// </summary>
    private static ProblemResult? CheckLimits(Changes changes, BucketRecord held, long size, string mimeType)
    {
        var (limit, source) = UploadEndpoints.FileLimit(held, changes.Settings);
        if (size > limit)
        {
            changes.Metrics.Upload("too_large");
            return UploadEndpoints.TooLarge(limit, source);
        }

        if (!MimeTypes.IsAllowed(mimeType, held.AllowedMimeTypes))
        {
            changes.Metrics.Upload("type_refused");
            return StorageErrors.MimeTypeNotAllowed.Problem(TypeRefused(held, mimeType));
        }

        return null;
    }

    /// <summary>Moves the staged blob to its key, or in a dry run records the file it would write.</summary>
    private static async Task PlaceAsync(Changes changes, StagedBlob staged, BlobKey key, CancellationToken cancellationToken)
    {
        if (changes.DryRun.Active)
        {
            changes.DryRun.RecordFile(key.Path, "create");
            return;
        }

        try
        {
            await changes.Blobs.CommitAsync(staged, key, cancellationToken).ConfigureAwait(false);
        }
        catch (BlobStoreUnavailableException exception)
        {
            changes.Metrics.Upload("failed");
            throw new ApiException(StorageErrors.Unavailable, exception.Message);
        }
    }

    /// <summary>The final owner of an upload under rules (AC-6), or <see langword="null"/> when the sent owner is refused.</summary>
    internal static Owned? OwnerFor(PermissionCaller caller, UserId? sent)
    {
        if (caller.Bypass)
        {
            return new Owned(sent);
        }

        // A user's file is the user's own; a guest's or an agent's has no owner. owner_id may only repeat that.
        UserId? self = caller.UserId is { } id ? UserId.From(id) : null;
        return sent is null || sent == self ? new Owned(self) : null;
    }

    internal sealed record Owned(UserId? Owner);

    /// <summary>
    /// The answer to a change of one file under rules (AC-5, AC-7): <c>404</c> when the caller may not read it, <c>403</c>
    /// when it may read it but <paramref name="allowed"/> says no, else <see langword="null"/>.
    /// </summary>
    private static ProblemResult? CheckChange(PermissionCaller caller, BucketRecord bucket, FileRecord file, string fileId,
        Func<PermissionRules, PermissionCaller, Guid?, bool> allowed)
    {
        var owner = file.OwnerId?.Value;
        if (!StorageAccess.CanRead(caller, bucket, owner))
        {
            return FileLookup.FileNotFound(fileId);
        }

        return allowed(StorageAccess.RulesOf(bucket), caller, owner) ? null : FileLookup.Denied($"You may not change the file '{fileId}'.");
    }

    internal sealed record Held(BucketRecord? Bucket, ProblemResult? Problem);

    /// <summary>
    /// In the metadata transaction: holds the project (a project being deleted answers <c>project.not_found</c>) and
    /// locks the bucket row <c>FOR SHARE</c>, answering it as it is now (a bucket deleted meanwhile, or closed to the
    /// caller meanwhile, answers <c>storage.bucket_not_found</c>), so the caller decides again on current rules.
    /// </summary>
    internal static async Task<Held> HoldAsync(Changes changes, NpgsqlConnection connection, NpgsqlTransaction transaction, BucketRecord bucket,
        CancellationToken cancellationToken)
    {
        var projectId = changes.ProjectId;
        if (!await changes.Projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return new Held(null, ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists."));
        }

        var id = bucket.Id.Value;
        var held = await changes.Db.Buckets.FromSql($"SELECT * FROM storage.buckets WHERE id = {id} FOR SHARE").AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return held is null || !StorageAccess.CanSee(changes.Caller, held)
            ? new Held(null, BucketEndpoints.NotFound(bucket.Name))
            : new Held(held, null);
    }

    private static async Task QueueBlobDeleteAsync(Changes changes, NpgsqlConnection connection, NpgsqlTransaction transaction, BlobKey key,
        CancellationToken cancellationToken)
    {
        if (changes.DryRun.Active)
        {
            changes.DryRun.RecordFile(key.Path, "delete");
        }

        await changes.Queue.EnqueueAsync(connection, transaction, StorageJobs.DeleteBlobs, DeleteBlobs.Of(key.ProjectId, key.BucketId, key.BlobId),
            new EnqueueOptions { DedupeKey = $"storage.delete_blobs:{key.BlobId:N}", OrganizationId = changes.Organization, ProjectId = key.ProjectId },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// After a change ends: a staged blob still in the temporary folder is removed, and a blob already moved into place
    /// whose row did not commit (<paramref name="placed"/>) is deleted, so a refused or failed change leaves no bytes. One
    /// whose commit may have gone through is not handed in: the sweep asks the rows.
    /// </summary>
    private static async Task CleanUpAsync(Changes changes, StagedBlob staged, BlobKey? placed)
    {
        await changes.Blobs.DiscardAsync(staged).ConfigureAwait(false);
        if (placed is { } key)
        {
            await changes.Blobs.DeleteAsync(key, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
