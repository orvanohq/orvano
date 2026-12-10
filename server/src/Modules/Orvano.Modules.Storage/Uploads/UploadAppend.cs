using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Storage.Access;
using Orvano.Modules.Storage.Blobs;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Files;
using Orvano.Modules.Storage.Persistence;
using Orvano.Wire.Api;
using Changes = Orvano.Modules.Storage.Files.FileEndpoints.Changes;

namespace Orvano.Modules.Storage.Uploads;

/// <summary>
/// <c>upload.append</c> (spec 0045, AC-7, AC-11 and AC-12): every check runs before a byte of the body is read; one
/// leased writer streams the chunk onto the partial blob, renewing its lease; the stored offset is recorded with no
/// request cancellation, so a dropped connection keeps what arrived; the chunk that completes the upload finishes it.
/// </summary>
internal static partial class UploadAppend
{
    /// <summary>The bytes the type is decided from once they all arrived (spec 0041's sniff length).</summary>
    public const int SniffLength = 512;

    public static async Task<Results<NoContent, ProblemResult>> AppendAsync(
        [FromRoute(Name = "bucket")] string bucketName,
        [FromRoute(Name = "upload_id")] string uploadId,
        HttpContext context,
        [FromServices] Changes changes,
        [FromServices] NpgsqlDataSource database,
        [FromServices] ILogger<StorageMetrics> logger,
        CancellationToken cancellationToken)
    {
        var request = context.Request;
        if (!TusHeaders.HasVersion(request))
        {
            return UploadEndpoints.VersionRefused();
        }

        if (!TusHeaders.IsChunk(request))
        {
            return StorageErrors.UploadMediaType.Problem("Send the chunk's bytes with Content-Type: application/offset+octet-stream.");
        }

        if (!TusHeaders.TryParseSize(request.Headers[ApiHeaders.UploadOffset], out var offset))
        {
            return UploadEndpoints.Invalid("Upload-Offset is required: where this chunk starts, 1 to 19 digits with no sign or leading zero.");
        }

        var dryRun = changes.DryRun.Active;
        if (dryRun && request.ContentLength is null)
        {
            return UploadEndpoints.Invalid("A dry run append needs a Content-Length, since it reads no byte of the body.");
        }

        // AC-6 and AC-7: the binding, then the bucket as it is now, then the limits, the state and the offset.
        var found = await UploadEndpoints.FindAsync(changes, bucketName, uploadId, cancellationToken).ConfigureAwait(false);
        if (found is not var (upload, bucket))
        {
            return Count(changes, UploadEndpoints.NotFound(uploadId));
        }

        // AC-9: every append to a finished upload answers 409 with its file, whatever its offset and body, so a retried
        // last chunk learns the file exists.
        if (upload.IsFinished)
        {
            return Count(changes, UploadEndpoints.Finished(upload));
        }

        var caller = changes.Caller;
        if (!StorageAccess.CanSee(caller, bucket))
        {
            return Count(changes, BucketEndpoints.NotFound(bucketName));
        }

        if (!StorageAccess.CanCreate(caller, bucket, upload.OwnerId?.Value))
        {
            return Count(changes, FileLookup.Denied($"You may not upload files to the bucket '{bucket.Name}'."));
        }

        var settings = changes.Settings;
        var (limit, source) = UploadEndpoints.FileLimit(bucket, settings);
        if (upload.Length > limit)
        {
            if (!dryRun)
            {
                await EndAsync(changes, upload, lease: null).ConfigureAwait(false);
            }

            return Count(changes, UploadEndpoints.TooLarge(limit, source));
        }

        // A stale offset first: a chunk sent again after its answer was lost is judged against where the upload stands,
        // so it learns 409 and asks HEAD, never a final 413 for bytes that were already stored.
        if (offset != upload.Received)
        {
            return Count(changes, OffsetMismatch(upload.Received));
        }

        var missing = upload.Length - upload.Received;
        if (request.ContentLength > missing)
        {
            return Count(changes, StorageErrors.FileTooLarge.Problem($"The chunk is {request.ContentLength} bytes but only {missing} bytes of the upload are missing."));
        }

        var now = changes.Time.GetUtcNow();
        if (dryRun)
        {
            // AC-16: every check before the body, no byte read, nothing changed.
            if (upload.LeaseId is not null && upload.LeaseUntil > now)
            {
                return UploadEndpoints.Busy();
            }

            context.Response.Headers[ApiHeaders.UploadOffset] = TusHeaders.Size(offset + (request.ContentLength ?? 0));
            context.Response.Headers[ApiHeaders.UploadExpires] = TusHeaders.Expires(UploadStore.ExpiryOf(upload.CreatedAt, now, settings.Uploads));
            context.Response.Headers.Connection = "close";
            return TypedResults.NoContent();
        }

        // AC-11: one writer at a time. A claim that fails because the offset moved meanwhile answers 409, else 423.
        var lease = Guid.NewGuid();
        if (!await UploadStore.ClaimAsync(changes.Db, changes.Callers, upload.Id, offset, lease, now, cancellationToken).ConfigureAwait(false))
        {
            var again = await UploadEndpoints.FindAsync(changes, bucketName, uploadId, cancellationToken).ConfigureAwait(false);
            return Count(changes, again switch
            {
                null => UploadEndpoints.NotFound(uploadId),
                var (current, _) when current.IsFinished => UploadEndpoints.Finished(current),
                var (current, _) when current.Received != offset => OffsetMismatch(current.Received),
                _ => UploadEndpoints.Busy(),
            });
        }

        // Kestrel may read one byte past the missing count, so the over limit stop is ours (AC-7), not a cut connection.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = missing + 1;
        }

        using var renewal = new LeaseRenewal(database, changes, upload, lease, logger);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, renewal.Lost);
        var key = new UploadKey(upload.ProjectId, upload.BucketId, upload.Id);
        var finishing = false;
        try
        {
            AppendResult appended;
            try
            {
                appended = await changes.Blobs.AppendAsync(key, offset, request.Body, missing, stop.Token).ConfigureAwait(false);
            }
            catch (BlobStoreUnavailableException exception)
            {
                return Count(changes, StorageErrors.Unavailable.Problem(exception.Message));
            }

            switch (appended.End)
            {
                case AppendEnd.Missing:
                    // AC-12: the partial blob is shorter than the stored offset (a crash after a finish moved it).
                    await EndAsync(changes, upload, lease).ConfigureAwait(false);
                    return Count(changes, UploadEndpoints.NotFound(uploadId));
                case AppendEnd.OverLimit:
                    return Count(changes, StorageErrors.FileTooLarge.Problem($"The chunk passed the {missing} bytes still missing from the upload; nothing of it was kept."));
            }

            if (renewal.Lost.IsCancellationRequested)
            {
                return Count(changes, StorageErrors.Unavailable.Problem("The upload's lease could not be kept while the chunk streamed; nothing of it was recorded. Ask HEAD and send it again."));
            }

            var reached = offset + appended.Written;
            finishing = appended.End == AppendEnd.Completed && reached == upload.Length;

            // AC-12: an upload reports its full length only once it is a file.
            var recorded = Math.Min(reached, upload.Length - 1);
            var recordedAt = changes.Time.GetUtcNow();
            var expiresAt = UploadStore.ExpiryOf(upload.CreatedAt, recordedAt, settings.Uploads);
            if (!await UploadStore.RecordAsync(changes.Db, changes.Callers, upload.Id, lease, recorded, expiresAt, recordedAt).ConfigureAwait(false))
            {
                finishing = false;
                return Count(changes, StorageErrors.Unavailable.Problem("The upload's lease was lost before the chunk could be recorded. Ask HEAD and send it again."));
            }

            changes.Metrics.Appended(appended.Written, StatusCodes.Status204NoContent);

            // AC-7: the type is decided once its first bytes are all here, against the bucket as this append read it.
            var sniff = (int)Math.Min(SniffLength, upload.Length);
            if (!finishing && offset < sniff && recorded >= sniff)
            {
                var head = await changes.Blobs.ReadHeadAsync(key, SniffLength, CancellationToken.None).ConfigureAwait(false);
                var mimeType = MimeTypes.Decide(head, upload.DeclaredType);
                if (!MimeTypes.IsAllowed(mimeType, bucket.AllowedMimeTypes))
                {
                    await EndAsync(changes, upload, lease).ConfigureAwait(false);
                    changes.Metrics.Resumable("refused");
                    return StorageErrors.MimeTypeNotAllowed.Problem(
                        $"The file's type is {mimeType}, which the bucket {bucket.Name} does not allow ({string.Join(", ", bucket.AllowedMimeTypes)}). The upload was deleted.");
                }
            }

            if (finishing)
            {
                var finished = await UploadFinish.RunAsync(context, changes, database, logger, upload, bucket, lease, CancellationToken.None, renewal).ConfigureAwait(false);
                if (finished.Problem is { } refused)
                {
                    return refused;
                }

                var headers = context.Response.Headers;
                headers[ApiHeaders.UploadOffset] = TusHeaders.Size(upload.Length);
                headers[ApiHeaders.UploadExpires] = TusHeaders.Expires(finished.Upload!.ExpiresAt);
                headers[ApiHeaders.FileId] = finished.File!.Id.ToString();
                return TypedResults.NoContent();
            }

            context.Response.Headers[ApiHeaders.UploadOffset] = TusHeaders.Size(recorded);
            context.Response.Headers[ApiHeaders.UploadExpires] = TusHeaders.Expires(expiresAt);
            return TypedResults.NoContent();
        }
        finally
        {
            await renewal.StopAsync().ConfigureAwait(false);
            if (!finishing)
            {
                await UploadStore.ReleaseAsync(changes.Db, changes.Callers, upload.Id, lease).ConfigureAwait(false);
            }
        }
    }

    internal static ProblemResult OffsetMismatch(long stored) =>
        StorageErrors.UploadOffsetMismatch.Problem($"The upload stands at {stored} bytes; send the chunk from there.")
            .WithHeader(ApiHeaders.UploadOffset, TusHeaders.Size(stored));

    /// <summary>
    /// Ends an upload a refusal ended (AC-7, AC-8, AC-12): deletes its row (under the lease when one is held) and its
    /// partial blob.
    /// </summary>
    internal static async Task EndAsync(Changes changes, UploadRecord upload, Guid? lease)
    {
        var key = new UploadKey(upload.ProjectId, upload.BucketId, upload.Id);
        var db = changes.Db;
        bool deleted;
        if (lease is { } held)
        {
            deleted = await UploadStore.DeleteLeasedAsync(db, changes.Callers, upload.Id, held).ConfigureAwait(false);
        }
        else
        {
            await using var transaction = await StorageSql.BeginAsync(db, changes.Callers, CancellationToken.None).ConfigureAwait(false);
            var idValue = upload.Id.Value;
            var now = changes.Time.GetUtcNow();
            deleted = await db.Database.ExecuteSqlAsync(
                $"DELETE FROM storage.uploads WHERE id = {idValue} AND state = 'receiving' AND (lease_id IS NULL OR lease_until <= {now})",
                CancellationToken.None).ConfigureAwait(false) == 1;
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        if (deleted)
        {
            await changes.Blobs.DeleteUploadAsync(key, CancellationToken.None).ConfigureAwait(false);
            changes.Metrics.Resumable("refused");
        }
    }

    private static ProblemResult Count(Changes changes, ProblemResult problem)
    {
        changes.Metrics.Appended(0, problem.Definition.Status);
        return problem;
    }

    /// <summary>
    /// Renews an append's lease every 20 seconds from its own connection while the chunk streams and the finish hashes
    /// (AC-8, AC-11). A renewal that fails cancels <see cref="Lost"/>, which stops the writer.
    /// </summary>
    internal sealed partial class LeaseRenewal : IDisposable
    {
        private readonly CancellationTokenSource _lost = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public LeaseRenewal(NpgsqlDataSource database, Changes changes, UploadRecord upload, Guid lease, ILogger logger)
        {
            var time = changes.Time;
            var projectId = upload.ProjectId;
            _loop = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(UploadStore.LeaseRenewal, time);
                try
                {
                    while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
                    {
                        if (!await UploadStore.RenewAsync(database, projectId, upload.Id, lease, time.GetUtcNow(), _stop.Token).ConfigureAwait(false))
                        {
                            LogRenewalFailed(logger, upload.Id.ToString());
                            await _lost.CancelAsync().ConfigureAwait(false);
                            return;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Stopped.
                }
            });
        }

        public CancellationToken Lost => _lost.Token;

        public async Task StopAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await _loop.ConfigureAwait(false);
        }

        public void Dispose()
        {
            _stop.Cancel();
            _lost.Dispose();
            _stop.Dispose();
        }

        [LoggerMessage(Level = LogLevel.Warning, Message = "Could not renew the lease of upload {UploadId}; its writer stops")]
        private static partial void LogRenewalFailed(ILogger logger, string uploadId);
    }
}
