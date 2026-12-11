using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.RateLimiting;
using Orvano.Infrastructure.Permissions;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Storage.Access;
using Orvano.Modules.Storage.Blobs;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Persistence;
using Orvano.Modules.Storage.Transforms;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Files;

/// <summary>A signed link to one file (spec 0043, AC-10).</summary>
/// <param name="Url">The link: anyone holding it may fetch this version of the file, with no credential, until it expires.</param>
/// <param name="ExpiresAt">When the link stops working.</param>
internal sealed record SignedFileUrl(string Url, DateTimeOffset ExpiresAt);

/// <summary>
/// File links (spec 0043, AC-10 to AC-15): <c>sign_url</c>, one of the file definitions mapped on both surfaces, and
/// <c>file.serve</c>, the one endpoint that serves bytes to a caller with no credential, for a public bucket's plain
/// link or a signed link.
/// </summary>
internal static partial class FileEndpoints
{
    private const string SignUrlSummary =
        "Sign a link to a file that anyone holding it may fetch with no credential until it expires. Replacing or deleting the file voids it. With w, h, fit, format or q the link serves only that transformed copy of an image.";

    /// <summary>
    /// Maps <c>file.serve</c>: <c>GET /v1/storage/files/{project_id}/{bucket}/{file_id}</c>, anonymous, its own rate
    /// limit tier, skipped by the SDK generator. The <c>prj_</c> constraint keeps every route of a bucket named <c>files</c>.
    /// </summary>
    public static void MapServe(RouteGroupBuilder v1)
    {
        v1.MapGet("/storage/files/{project_id:regex(^prj_)}/{bucket}/{file_id}", ServeAsync)
            .WithSurface(ApiSurface.Client)
            .AllowAnonymous()
            .UsesFileRateLimit()
            .ServedByUrl()
            .WithName("file.serve")
            .WithSummary("Serve a file's bytes by link: a plain link for a public bucket's file, or a signed link with expires and signature. No credential is read.")
            .WithErrors(StorageErrors.FileNotFound, StorageErrors.UrlExpired, StorageErrors.Unavailable,
                StorageErrors.TransformUnsupported, StorageErrors.ImageTooLarge, StorageErrors.TransformBusy)
            .WithTransformParameters()
            .Produces<Stream>(StatusCodes.Status200OK, Binary);
    }

    private static async Task<Results<Ok<SignedFileUrl>, ProblemResult>> SignUrlAsync(
        [FromRoute(Name = "bucket")] string bucketName,
        [FromRoute(Name = "file_id")] string fileId,
        [Description("How long the link works, in whole seconds: 1 to Storage:SignedUrls:MaxLifetime (7 days by default). Default Storage:SignedUrls:DefaultLifetime (1 hour).")]
        [FromQuery(Name = "expires_in")] long? expiresIn,
        HttpContext context,
        StorageDbContext db,
        ICallerDatabase callers,
        IKeyedHash hash,
        PublicUrl publicUrl,
        IOptions<StorageOptions> options,
        TimeProvider time,
        ImageTransforms transforms,
        StorageMetrics metrics,
        CancellationToken cancellationToken)
    {
        var lifetimes = options.Value.SignedUrls;
        var seconds = expiresIn ?? (long)lifetimes.DefaultLifetime.TotalSeconds;
        var max = (long)lifetimes.MaxLifetime.TotalSeconds;
        var errors = new List<FieldError>();
        if (seconds < 1 || seconds > max)
        {
            errors.Add(new FieldError("query", "expires_in", "out_of_range", $"expires_in is 1 to {max} seconds."));
        }

        // Spec 0049, AC-15: a link may carry one transform, checked like a download's before the lookup.
        var transform = TransformParams.Parse(QueryPairs.Of(context.Request), transforms.MaxDimension, out var transformErrors);
        errors.AddRange(transformErrors);
        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        FileLookup.Found found;
        await using (var transaction = await StorageSql.BeginAsync(db, callers, cancellationToken).ConfigureAwait(false))
        {
            found = await FileLookup.FindAsync(db, callers.Caller, bucketName, fileId, FileLock.None, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (found.Problem is { } problem)
        {
            return problem;
        }

        var (bucket, file) = (found.Bucket!, found.File!);
        if (!StorageAccess.CanRead(callers.Caller, bucket, file.OwnerId?.Value))
        {
            return FileLookup.FileNotFound(fileId);
        }

        if (transform is not null && transforms.RefuseForSigning(file) is { } refused)
        {
            return refused;
        }

        var expires = time.GetUtcNow().ToUnixTimeSeconds() + seconds;
        var signature = SignedLinks.Sign(hash, callers.Project, bucket.Name, file.Id, file.BlobId, expires, transform?.LinkText);
        var parameters = transform is null ? "" : transform.QueryText + "&";
        var url = $"{publicUrl.Origin}{SignedLinks.PathOf(callers.Project, bucket.Name, file.Id)}?{parameters}expires={expires}&signature={signature}";
        context.Response.Headers.CacheControl = "no-store";
        metrics.UrlSigned();
        return TypedResults.Ok(new SignedFileUrl(url, DateTimeOffset.FromUnixTimeSeconds(expires)));
    }

    private static async Task<Results<FileStreamHttpResult, ProblemResult>> ServeAsync(
        [FromRoute(Name = "project_id")] string projectText,
        [FromRoute(Name = "bucket")] string bucketName,
        [FromRoute(Name = "file_id")] string fileId,
        HttpContext context,
        StorageDbContext db,
        IProjectDirectory projects,
        IKeyedHash hash,
        IBlobStore blobs,
        IOptions<StorageOptions> options,
        TimeProvider time,
        ImageTransforms transforms,
        StorageMetrics metrics,
        ILogger<StorageMetrics> logger,
        CancellationToken cancellationToken)
    {
        // AC-12, and spec 0049 AC-14: the query holds only the five transform keys, expires and signature, each once and
        // non empty, keys compared as sent; expires and signature come together or not at all.
        var pairs = QueryPairs.Of(context.Request);
        var sent = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in pairs)
        {
            if (!ServeKeys.Contains(name) || value.Length == 0 || !sent.TryAdd(name, value))
            {
                return Refused(metrics, pairs.Any(pair => pair.Key is "expires" or "signature"), fileId);
            }
        }

        var signed = sent.ContainsKey("expires") || sent.ContainsKey("signature");
        if (signed && !(sent.ContainsKey("expires") && sent.ContainsKey("signature")))
        {
            return Refused(metrics, signed, fileId);
        }

        // Then a bad transform value: 400, from the query text alone, so it reveals nothing about the file.
        var transform = TransformParams.Parse(pairs, transforms.MaxDimension, out var transformErrors);
        if (transformErrors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. transformErrors]);
        }

        long expires = 0;
        string? signature = null;
        if (signed)
        {
            if (!SignedLinks.TryParseExpires(sent["expires"], out expires))
            {
                return Refused(metrics, signed, fileId);
            }

            signature = sent["signature"];
            var now = time.GetUtcNow().ToUnixTimeSeconds();
            if (expires <= now)
            {
                metrics.UrlServed("signed", StatusCodes.Status403Forbidden);
                return StorageErrors.UrlExpired.Problem("This link has expired. Ask for a new one.");
            }

            if (expires > now + (long)options.Value.SignedUrls.MaxLifetime.TotalSeconds + 60)
            {
                return Refused(metrics, signed, fileId);
            }
        }

        if (!OrvanoId.TryParse<ProjectId>(projectText, out var projectId, out _) || !FileId.TryParse(fileId, null, out var id)
            || await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false) is null)
        {
            return Refused(metrics, signed, fileId);
        }

        BucketRecord? bucket;
        FileRecord? file = null;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = StorageSql.Raw(db, transaction);
            await StorageSql.UseProjectAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
            bucket = await BucketEndpoints.FindAsync(db, bucketName, tracked: false, cancellationToken).ConfigureAwait(false);
            if (bucket is not null)
            {
                file = await FileLookup.FindFileAsync(db, bucket.Id, id, forUpdate: false, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        // AC-12: a signed link is checked whatever the bucket's flag; a plain one serves only a public bucket. Every
        // field of the signed message comes from the stored rows.
        var allowed = bucket is not null && file is not null
            && (signed
                ? SignedLinks.Verify(hash, projectId, bucket.Name, file.Id, file.BlobId, expires, signature!, transform?.LinkText)
                : bucket.Public);
        if (!allowed)
        {
            return Refused(metrics, signed, fileId);
        }

        var kind = signed ? "signed" : "plain";
        var cacheControl = signed ? DownloadHeaders.CacheControl : "public, no-cache";
        var result = transform is null
            ? await SendAsync(context, bucket!, file!, blobs, metrics, logger, cacheControl, cancellationToken).ConfigureAwait(false)
            : await transforms.SendAsync(context, bucket!, file!, transform, credentialed: signed, cacheControl, cancellationToken).ConfigureAwait(false);
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        metrics.UrlServed(kind, result.Result is ProblemResult problem ? problem.Definition.Status : StatusCodes.Status200OK);
        return result;
    }

    /// <summary>The query keys <c>file.serve</c> takes (spec 0043, AC-12; spec 0049, AC-14).</summary>
    private static readonly HashSet<string> ServeKeys = new(["expires", "signature", .. TransformParams.Keys], StringComparer.Ordinal);

    private static ProblemResult Refused(StorageMetrics metrics, bool signed, string fileId)
    {
        metrics.UrlServed(signed ? "signed" : "plain", StatusCodes.Status404NotFound);
        return FileLookup.FileNotFound(fileId);
    }

    /// <summary>Streams a file's bytes under <see cref="DownloadHeaders"/>, or <c>503</c> <c>storage.unavailable</c> when they are missing.</summary>
    private static async Task<Results<FileStreamHttpResult, ProblemResult>> SendAsync(HttpContext context, BucketRecord bucket, FileRecord file, IBlobStore blobs,
        StorageMetrics metrics, ILogger logger, string cacheControl, CancellationToken cancellationToken)
    {
        var key = new BlobKey(file.ProjectId, bucket.Id, file.BlobId);
        Stream? stream;
        try
        {
            stream = await blobs.OpenReadAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (BlobStoreUnavailableException exception)
        {
            LogUnreadable(logger, file.Id.ToString(), exception);
            stream = null;
        }

        if (stream is null)
        {
            LogMissing(logger, file.Id.ToString(), bucket.Name);
            metrics.Download(StatusCodes.Status503ServiceUnavailable);
            return StorageErrors.Unavailable.Problem($"The bytes of the file {file.Id} cannot be read right now.");
        }

        DownloadHeaders.Apply(context.Response, file.Name, cacheControl);
        metrics.Download(StatusCodes.Status200OK);
        var etag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{Convert.ToHexStringLower(file.Sha256)}\"");
        return TypedResults.Stream(stream, file.MimeType, fileDownloadName: null, lastModified: file.UpdatedAt, entityTag: etag, enableRangeProcessing: true);
    }
}
