using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Storage.Blobs;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Files;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Transforms;

/// <summary>
/// The one entry the download, <c>sign_url</c> and serve handlers call after their access decision (spec 0049, AC-1,
/// AC-5 to AC-13). In order: transforms on, stored type, stored size, a matching <c>If-None-Match</c> (<c>304</c>), a
/// remembered <c>422</c>, the cache, then the gate, which reads the source outside any transaction, runs the transformer
/// on a thread pool thread and writes the result through <c>tmp/</c>.
/// </summary>
internal sealed partial class ImageTransforms(
    IOptions<StorageOptions> options,
    TransformCache cache,
    TransformGate gate,
    IBlobStore blobs,
    StorageMetrics metrics,
    TimeProvider time,
    ILogger<ImageTransforms> logger)
{
    /// <summary>The <c>Retry-After</c> of a busy answer, in seconds (AC-8).</summary>
    public const int RetryAfterSeconds = 5;

    private readonly TransformOptions _settings = options.Value.Transforms;

    /// <summary>The largest <c>w</c> or <c>h</c>, for parsing (AC-2).</summary>
    public int MaxDimension => _settings.MaxOutputDimension;

    /// <summary>Whether transforms are on, so a browse may sign thumbnail links at all (spec 0052, AC-4).</summary>
    public bool ThumbnailsOn => _settings.Enabled;

    /// <summary>
    /// Whether a browse signs a thumbnail for <paramref name="file"/> (spec 0052, AC-4): transforms on, one of the four
    /// source types, and no larger than <c>Storage:Transforms:MaxInputBytes</c>, so the link is not known to fail.
    /// </summary>
    public bool CanThumbnail(FileRecord file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return _settings.Enabled && file.Size <= _settings.MaxInputBytes && TransformPlan.SourceOf(file.MimeType) is not null;
    }

    /// <summary>
    /// For <c>sign_url</c> with parameters (AC-15): <c>422</c> when transforms are off or the stored type is not one of
    /// the four, else <see langword="null"/>. The byte and pixel caps wait for the link's use.
    /// </summary>
    public ProblemResult? RefuseForSigning(FileRecord file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!_settings.Enabled)
        {
            return Off();
        }

        return TransformPlan.SourceOf(file.MimeType) is null ? UnsupportedType(file) : null;
    }

    /// <summary>
    /// Answers a transformed copy of <paramref name="file"/>. <paramref name="credentialed"/> is false for a guest and a
    /// plain public link (AC-8, AC-10).
    /// </summary>
    public async Task<Results<FileStreamHttpResult, ProblemResult>> SendAsync(HttpContext context, BucketRecord bucket, FileRecord file,
        TransformParams request, bool credentialed, string cacheControl, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(bucket);
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(request);

        if (!_settings.Enabled)
        {
            metrics.Transform("refused");
            return Off();
        }

        if (TransformPlan.SourceOf(file.MimeType) is not { } source)
        {
            metrics.Transform("refused");
            return UnsupportedType(file);
        }

        if (file.Size > _settings.MaxInputBytes)
        {
            metrics.Transform("refused");
            return StorageErrors.ImageTooLarge.Problem(
                $"The file is {file.Size} bytes, over the limit of {_settings.MaxInputBytes} bytes for transforms (Storage:Transforms:MaxInputBytes).");
        }

        var plan = TransformPlan.Resolve(request, source, _settings.MaxOutputDimension);
        var etag = new EntityTagHeaderValue(plan.ETagFor(Convert.ToHexStringLower(file.Sha256)));
        var name = plan.NameFor(file.Name);

        // AC-13: a matching If-None-Match answers 304 before any byte is read; the result's own precondition check does it.
        if (Matches(context.Request, etag))
        {
            metrics.Transform("hit");
            return Answer(context, Stream.Null, plan, file, name, etag, cacheControl);
        }

        var blob = new BlobKey(file.ProjectId, bucket.Id, file.BlobId);
        var path = cache.PathOf(blob, plan);
        if (gate.Remembered(path) is { } remembered)
        {
            metrics.Transform("refused");
            return remembered.Error.Problem(remembered.Detail);
        }

        if (cache.TryOpen(path) is { } hit)
        {
            metrics.Transform("hit");
            return Answer(context, hit, plan, file, name, etag, cacheControl);
        }

        var admitted = cache.ShouldAdmit(path, credentialed);
        TransformWork work;
        try
        {
            work = gate.Join(path, file.ProjectId, credentialed, () => ProduceAsync(blob, file, plan, path, admitted));
        }
        catch (TransformBusyException)
        {
            return Busy();
        }

        try
        {
            TransformResult result;
            try
            {
                result = await work.Done.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (TransformBusyException)
            {
                return Busy();
            }
            catch (TransformRefusedException refused)
            {
                metrics.Transform("refused");
                LogRefused(logger, file.Id, refused.Error.Code);
                return refused.Error.Problem(refused.Message);
            }
            catch (Exception exception) when (exception is BlobStoreUnavailableException or SourceUnreadableException)
            {
                metrics.Transform("failed");
                LogUnreadable(logger, file.Id, exception);
                return StorageErrors.Unavailable.Problem($"The bytes of the file {file.Id} cannot be read right now.");
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                metrics.Transform("failed");
                LogFailed(logger, file.Id, exception);
                return StorageErrors.Unavailable.Problem($"The image transform of the file {file.Id} failed.");
            }

            FileStream stream;
            try
            {
                stream = new FileStream(result.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 0, FileOptions.Asynchronous);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A trim raced the rename into the cache: rare, and the next request makes it again.
                metrics.Transform("failed");
                LogFailed(logger, file.Id, exception);
                return StorageErrors.Unavailable.Problem($"The image transform of the file {file.Id} failed.");
            }

            metrics.Transform("made");
            return Answer(context, stream, plan, file, name, etag, cacheControl);
        }
        finally
        {
            // The open stream keeps a temporary result readable after its delete (FileShare.Delete; Unix unlink).
            TransformGate.Leave(work);
        }
    }

    // Runs once per cache path while holding a slot: read the source, transform it into tmp/, admit it or keep it temporary.
    private async Task<TransformResult> ProduceAsync(BlobKey blob, FileRecord file, TransformPlan plan, string path, bool admitted)
    {
        var started = time.GetTimestamp();
        var length = checked((int)file.Size);
        var input = GC.AllocateUninitializedArray<byte>(length);
        var source = await blobs.OpenReadAsync(blob, CancellationToken.None).ConfigureAwait(false)
            ?? throw new SourceUnreadableException("The source blob is missing from the store.");
        await using (source.ConfigureAwait(false))
        {
            var read = 0;
            while (read < length)
            {
                var count = await source.ReadAsync(input.AsMemory(read, length - read), CancellationToken.None).ConfigureAwait(false);
                if (count == 0)
                {
                    throw new SourceUnreadableException("The store answered fewer bytes than the file row holds.");
                }

                read += count;
            }

            // AC-7: at most one byte more, never a bigger buffer.
            var probe = new byte[1];
            if (await source.ReadAsync(probe, CancellationToken.None).ConfigureAwait(false) != 0)
            {
                throw new SourceUnreadableException("The store answered more bytes than the file row holds.");
            }
        }

        string temp;
        long size;
        try
        {
            var output = cache.CreateTemp(out temp);
            await using (output.ConfigureAwait(false))
            {
                try
                {
                    await Task.Run(() => ImageTransformer.Run(input, length, plan, _settings, output)).ConfigureAwait(false);
                    await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                    size = output.Length;
                }
                catch
                {
                    await output.DisposeAsync().ConfigureAwait(false);
                    TransformCache.TryDelete(temp);
                    throw;
                }
            }
        }
        catch (TransformRefusedException refused)
        {
            // AC-8: a 422 found after the read is remembered for this blob and key.
            gate.Remember(path, refused.Error, refused.Message);
            throw;
        }

        metrics.TransformTook(time.GetElapsedTime(started));
        var kept = cache.Admit(temp, path, size, admitted);
        return kept is null ? new TransformResult(temp, Temporary: true) : new TransformResult(kept, Temporary: false);
    }

    private static Results<FileStreamHttpResult, ProblemResult> Answer(HttpContext context, Stream stream, TransformPlan plan, FileRecord file, string name,
        EntityTagHeaderValue etag, string cacheControl)
    {
        DownloadHeaders.Apply(context.Response, name, cacheControl);
        return TypedResults.Stream(stream, plan.ContentType, fileDownloadName: null, lastModified: file.UpdatedAt, entityTag: etag, enableRangeProcessing: true);
    }

    private static bool Matches(HttpRequest request, EntityTagHeaderValue etag)
    {
        var sent = request.GetTypedHeaders().IfNoneMatch;
        return sent is { Count: > 0 } && sent.Any(tag => tag.Equals(EntityTagHeaderValue.Any) || tag.Compare(etag, useStrongComparison: false));
    }

    private ProblemResult Busy()
    {
        metrics.Transform("busy");
        return StorageErrors.TransformBusy.Problem($"Too many image transforms are running. Try again in {RetryAfterSeconds} seconds.")
            .WithHeader("Retry-After", RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static ProblemResult Off() =>
        StorageErrors.TransformUnsupported.Problem("Image transforms are turned off on this instance (Storage:Transforms:Enabled).");

    private static ProblemResult UnsupportedType(FileRecord file) =>
        StorageErrors.TransformUnsupported.Problem($"Files of type {file.MimeType} cannot be transformed. Only JPEG, PNG, WebP and GIF images can.");

    [LoggerMessage(Level = LogLevel.Information, Message = "An image transform of file {FileId} was refused with {Code}")]
    private static partial void LogRefused(ILogger logger, FileId fileId, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "The bytes of file {FileId} cannot be read for an image transform")]
    private static partial void LogUnreadable(ILogger logger, FileId fileId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The image transform of file {FileId} failed")]
    private static partial void LogFailed(ILogger logger, FileId fileId, Exception exception);
}

/// <summary>The store answered a different length than the row holds, or no blob (spec 0049, AC-7, AC-12): <c>503</c>.</summary>
internal sealed class SourceUnreadableException(string message) : Exception(message);
