using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Storage.Access;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Persistence;
using Orvano.Modules.Storage.Transforms;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Storage.Files;

/// <summary>
/// The file endpoints (spec 0041, "API surface"): seven definitions, each mapped twice, as a <c>client</c> endpoint
/// under <c>/v1/storage/{bucket}/files</c> (guests allowed, a scope mark) and as a <c>management</c> twin under
/// <c>/v1/storage/buckets/{bucket}/files</c> (a role mark, agents by scope). The pairs differ only by path, surface,
/// name and access mark; one handler runs each action, and only <see cref="StorageAccess"/> decides access.
/// </summary>
internal static partial class FileEndpoints
{
    /// <summary>A list cursor holds a name of up to 1,024 bytes, escaped, plus an ID.</summary>
    public const int MaxCursorLength = 8 * 1024;

    private const string Multipart = "multipart/form-data";

    // AC-7: the router lets every content type through, so a body that is not multipart reaches the upload reader and
    // answers 400 storage.upload_invalid rather than the router's bare 415; the contract keeps only the multipart body.
    private const string AnyType = "*/*";

    private const string Binary = "application/octet-stream";

    /// <summary>One endpoint definition, mapped on both surfaces.</summary>
    internal sealed record Definition(string Name, string Method, string Pattern, Delegate Handler, bool Change, string Summary, ErrorDefinition[] Errors,
        Action<RouteHandlerBuilder>? Configure = null);

    private static readonly ErrorDefinition[] ReadErrors =
        [ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, StorageErrors.BucketNotFound];

    private static readonly ErrorDefinition[] UploadErrors =
    [
        ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, StorageErrors.BucketNotFound, StorageErrors.FileTooLarge,
        StorageErrors.MimeTypeNotAllowed, StorageErrors.UploadInvalid, StorageErrors.Unavailable, StorageErrors.PermissionDenied,
    ];

    private const string ListFilesTool = """
        List the files in one storage bucket, ordered by name, one page at a time (limit 1 to 200, default 50; pass the answer's next_cursor as cursor for the next page). prefix keeps only names that start with it, matched literally. Each file shows its ID, name, size in bytes, type, SHA-256, owner and metadata; the bytes are not returned. An agent token without admin acts under the bucket's rules like a guest: it sees only files the read rule lets guests see, gets bucket_not_found when the rules name nothing it matches, and permission_denied when it may never read.
        """;

    /// <summary>The definitions, in the order they map.</summary>
    public static IReadOnlyList<Definition> Definitions(long maxUploadBody) =>
    [
        new("list", "GET", "", ListAsync, false,
            "List a bucket's files ordered by name, optionally only names starting with a prefix.",
            [.. ReadErrors, StorageErrors.PermissionDenied], b => b.WithCursorLimit(MaxCursorLength)),
        new("upload", "POST", "", UploadAsync, true,
            "Upload a file in one multipart/form-data request: a part named file, and optionally name, metadata (a JSON object) and owner_id.",
            UploadErrors, b => b.Accepts<UploadFileForm>(Multipart, AnyType).WithStreamedBody(maxUploadBody)),
        new("get", "GET", "/{file_id}", GetAsync, false,
            "Get a file's name, size, type, SHA-256, owner and metadata.",
            [.. ReadErrors, StorageErrors.FileNotFound]),
        new("download", "GET", "/{file_id}/content", DownloadAsync, false,
            "Download a file's bytes, always as an attachment under a sandboxing Content-Security-Policy. Range answers 206 (416 when it cannot be met) and If-None-Match with the ETag answers 304. With w, h, fit, format or q it answers a resized or converted copy of a JPEG, PNG, WebP or GIF image.",
            [.. ReadErrors, StorageErrors.FileNotFound, StorageErrors.Unavailable, StorageErrors.TransformUnsupported, StorageErrors.ImageTooLarge, StorageErrors.TransformBusy],
            b => b.Produces<Stream>(StatusCodes.Status200OK, Binary).WithTransformParameters()),
        new("update", "PATCH", "/{file_id}", UpdateAsync, true,
            "Rename a file, replace its metadata or change its owner. Its bytes stay.",
            [.. ReadErrors, StorageErrors.FileNotFound, StorageErrors.PermissionDenied]),
        new("replace", "POST", "/{file_id}/content", ReplaceAsync, true,
            "Replace a file's bytes with a multipart/form-data body holding only a part named file. Its ID, name, metadata and owner stay.",
            [.. UploadErrors, StorageErrors.FileNotFound], b => b.Accepts<ReplaceFileForm>(Multipart, AnyType).WithStreamedBody(maxUploadBody)),
        new("sign_url", "GET", "/{file_id}/url", SignUrlAsync, false, SignUrlSummary,
            [.. ReadErrors, StorageErrors.FileNotFound, StorageErrors.TransformUnsupported], b => b.WithTransformParameters()),
        new("delete", "DELETE", "/{file_id}", DeleteAsync, true,
            "Delete a file. Its bytes leave the disk shortly after.",
            [.. ReadErrors, StorageErrors.FileNotFound, StorageErrors.PermissionDenied]),
    ];

    /// <summary>Maps the <c>client</c> endpoints under <c>/v1/storage/{bucket}/files</c>.</summary>
    public static void MapClient(RouteGroupBuilder v1, long maxUploadBody)
    {
        var files = v1.MapGroup("/storage/{bucket}/files").WithSurface(ApiSurface.Client).AllowsGuests().RequiresProject();
        foreach (var definition in Definitions(maxUploadBody))
        {
            Map(files, definition, "file.", definition.Errors).RequiresScope(definition.Change ? ApiScopes.StorageWrite : ApiScopes.StorageRead);
        }
    }

    /// <summary>Maps the <c>management</c> twins under <c>/v1/storage/buckets/{bucket}/files</c>.</summary>
    public static void MapManagement(RouteGroupBuilder buckets, long maxUploadBody)
    {
        var files = buckets.MapGroup("/{bucket}/files");
        foreach (var definition in Definitions(maxUploadBody))
        {
            var scope = definition.Change ? ApiScopes.StorageWrite : ApiScopes.StorageRead;
            var builder = Map(files, definition, "bucket_file.", definition.Change ? [.. definition.Errors, AccessErrors.CsrfFailed] : definition.Errors)
                .RequiresRole(definition.Change ? ApiRole.Developer : ApiRole.Viewer)
                .AllowsAgents(scope);
            if (definition.Name == "list")
            {
                builder.McpTool("list_files", "List files", ListFilesTool);
            }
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

    private static async Task<Results<Ok<Page<StoredFile>>, ProblemResult>> ListAsync(
        [FromRoute(Name = "bucket")] string bucketName,
        PageRequest page,
        [Description("Only files whose name starts with this text, matched literally (% and _ are not wildcards). At most 1,024 bytes.")][FromQuery(Name = "prefix")] string? prefix,
        StorageDbContext db,
        ICallerDatabase callers,
        CancellationToken cancellationToken)
    {
        if (prefix is not null && !FileNames.IsPrefixAllowed(prefix))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("query", "prefix", "too_long", $"prefix is at most {FileNames.MaxBytes} bytes of UTF-8."));
        }

        string? afterName = null;
        Guid? afterId = null;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != System.Text.Json.JsonValueKind.String || keys[1].ValueKind != System.Text.Json.JsonValueKind.String
                || !Wire.Ids.FileId.TryParse(keys[1].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            afterName = keys[0].GetString();
            afterId = id.Value;
        }

        await using var transaction = await StorageSql.BeginAsync(db, callers, cancellationToken).ConfigureAwait(false);
        var bucket = await BucketEndpoints.FindAsync(db, bucketName, tracked: false, cancellationToken).ConfigureAwait(false);
        if (bucket is null || !StorageAccess.CanSee(callers.Caller, bucket))
        {
            return BucketEndpoints.NotFound(bucketName);
        }

        // Spec 0043, AC-8: the rules filter in SQL, before the page is cut.
        var scope = StorageAccess.ReadScopeOf(callers.Caller, bucket);
        if (scope == ReadScope.None)
        {
            return FileLookup.Denied($"You may not list the files of the bucket '{bucket.Name}'.");
        }

        Guid? onlyOwner = scope == ReadScope.Own ? callers.Caller.UserId : null;
        var bucketId = bucket.Id.Value;
        var rows = await db.Files
            .FromSql($"""
                SELECT * FROM storage.files
                WHERE bucket_id = {bucketId}
                  AND ({onlyOwner}::uuid IS NULL OR owner_id = {onlyOwner}::uuid)
                  AND ({afterName}::text IS NULL OR (name, id) > ({afterName}::text COLLATE "C", {afterId}::uuid))
                  AND ({prefix}::text IS NULL OR name ^@ ({prefix}::text COLLATE "C"))
                ORDER BY name COLLATE "C", id
                LIMIT {page.Limit + 1}
                """)
            .AsNoTracking()
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(f => StoredFile.From(f, bucket))], f => [f.Name, f.Id.ToString()]));
    }

    private static async Task<Results<Ok<StoredFile>, ProblemResult>> GetAsync(
        [FromRoute(Name = "bucket")] string bucketName,
        [FromRoute(Name = "file_id")] string fileId,
        StorageDbContext db,
        ICallerDatabase callers,
        CancellationToken cancellationToken)
    {
        await using var transaction = await StorageSql.BeginAsync(db, callers, cancellationToken).ConfigureAwait(false);
        var found = await FileLookup.FindAsync(db, callers.Caller, bucketName, fileId, FileLock.None, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (found.Problem is { } problem)
        {
            return problem;
        }

        var (bucket, file) = (found.Bucket!, found.File!);
        return StorageAccess.CanRead(callers.Caller, bucket, file.OwnerId?.Value)
            ? TypedResults.Ok(StoredFile.From(file, bucket))
            : FileLookup.FileNotFound(fileId);
    }

    private static async Task<Results<FileStreamHttpResult, ProblemResult>> DownloadAsync(
        [FromRoute(Name = "bucket")] string bucketName,
        [FromRoute(Name = "file_id")] string fileId,
        HttpContext context,
        StorageDbContext db,
        ICallerDatabase callers,
        Blobs.IBlobStore blobs,
        ImageTransforms transforms,
        StorageMetrics metrics,
        ILogger<StorageMetrics> logger,
        CancellationToken cancellationToken)
    {
        // Spec 0049, AC-2: the parameters are read from the query text itself (case sensitive), checked before any lookup.
        var transform = TransformParams.Parse(QueryPairs.Of(context.Request), transforms.MaxDimension, out var transformErrors);
        if (transformErrors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. transformErrors]);
        }

        FileLookup.Found found;
        await using (var transaction = await StorageSql.BeginAsync(db, callers, cancellationToken).ConfigureAwait(false))
        {
            found = await FileLookup.FindAsync(db, callers.Caller, bucketName, fileId, FileLock.None, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (found.Problem is { } problem)
        {
            metrics.Download(StatusCodes.Status404NotFound);
            return problem;
        }

        var (bucket, file) = (found.Bucket!, found.File!);
        if (!StorageAccess.CanRead(callers.Caller, bucket, file.OwnerId?.Value))
        {
            metrics.Download(StatusCodes.Status404NotFound);
            return FileLookup.FileNotFound(fileId);
        }

        if (transform is not null)
        {
            var credentialed = callers.Caller.Kind != CallerKind.Guest;
            return await transforms.SendAsync(context, bucket, file, transform, credentialed, DownloadHeaders.CacheControl, cancellationToken).ConfigureAwait(false);
        }

        return await SendAsync(context, bucket, file, blobs, metrics, logger, DownloadHeaders.CacheControl, cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The bytes of file {FileId} in bucket {Bucket} are missing from the blob store")]
    private static partial void LogMissing(ILogger logger, string fileId, string bucket);

    [LoggerMessage(Level = LogLevel.Error, Message = "The bytes of file {FileId} cannot be read from the blob store")]
    private static partial void LogUnreadable(ILogger logger, string fileId, Exception exception);
}

/// <summary>The headers of AC-11, set on every download answer whatever the stored type.</summary>
internal static class DownloadHeaders
{
    public const string ContentSecurityPolicy = "default-src 'none'; sandbox; frame-ancestors 'none'";

    public const string CacheControl = "private, no-cache";

    public static void Apply(HttpResponse response, string name, string cacheControl = CacheControl)
    {
        ArgumentNullException.ThrowIfNull(response);
        var headers = response.Headers;
        headers.ContentDisposition = FileNames.ContentDisposition(name);
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.CacheControl = cacheControl;
    }
}
