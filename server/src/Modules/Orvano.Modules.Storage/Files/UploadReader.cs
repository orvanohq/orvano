using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Storage.Blobs;

namespace Orvano.Modules.Storage.Files;

/// <summary>What an upload's body held: the staged bytes and the text parts, still unchecked.</summary>
internal sealed record UploadParts(StagedBlob Blob, string? FileName, string? DeclaredType, string? Name, string? Metadata, string? OwnerId);

/// <summary>An upload was refused while its body was read; <see cref="Outcome"/> is the meter's outcome.</summary>
internal sealed class UploadRefusedException(ApiException problem, string outcome) : Exception(problem.Message, problem)
{
    public ApiException Problem { get; } = problem;

    public string Outcome { get; } = outcome;
}

/// <summary>
/// Reads an upload's <c>multipart/form-data</c> body as it streams (spec 0041, AC-7 and AC-8): the <c>file</c> part
/// straight into a staged blob, the text parts into memory under small caps. Nothing buffers the whole file.
/// </summary>
internal static class UploadReader
{
    /// <summary>The multipart overhead allowed above the file limit.</summary>
    public const long Overhead = 64 * 1024;

    public const int MaxParts = 4;

    public const int MaxTextBytes = 32 * 1024;

    public const int MaxBoundaryLength = 70;

    public const int MaxHeadersPerPart = 16;

    public const int MaxHeaderBytesPerPart = 16 * 1024;

    private static readonly string[] TextParts = ["name", "metadata", "owner_id"];

    /// <summary>
    /// Refuses an oversized <c>Content-Length</c> before reading and lowers the request's body limit to
    /// <paramref name="limit"/> plus the overhead. <paramref name="source"/> names the setting the limit came from.
    /// </summary>
    public static void CheckLength(HttpContext context, long limit, string source)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Request.ContentLength is { } length && length > limit + Overhead)
        {
            throw TooLarge(limit, source);
        }

        var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false })
        {
            feature.MaxRequestBodySize = limit + Overhead;
        }
    }

    /// <summary>Reads the body. With <paramref name="fileOnly"/> (a replace) any part other than <c>file</c> is refused.</summary>
    public static async Task<UploadParts> ReadAsync(HttpContext context, IBlobStore blobs, long limit, string source, bool fileOnly, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var boundary = BoundaryOf(context.Request.ContentType);
        var reader = new MultipartReader(boundary, context.Request.Body)
        {
            HeadersCountLimit = MaxHeadersPerPart,
            HeadersLengthLimit = MaxHeaderBytesPerPart,
        };

        StagedBlob? blob = null;
        string? fileName = null;
        string? declared = null;
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        var textBytes = 0;
        var parts = 0;
        try
        {
            while (await reader.ReadNextSectionAsync(cancellationToken).ConfigureAwait(false) is { } section)
            {
                if (++parts > MaxParts)
                {
                    throw Invalid($"An upload has at most {MaxParts} parts: file, and optionally name, metadata and owner_id.");
                }

                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                    || !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase)
                    || HeaderUtilities.RemoveQuotes(disposition.Name).Value is not { Length: > 0 } partName)
                {
                    throw Invalid("Every part needs a Content-Disposition of form-data with a name.");
                }

                if (partName == "file")
                {
                    if (blob is not null)
                    {
                        throw Invalid("An upload has exactly one file part.");
                    }

                    fileName = FileNameOf(disposition);
                    declared = section.ContentType;
                    blob = await blobs.StageAsync(section.Body, limit, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (fileOnly || !TextParts.Contains(partName, StringComparer.Ordinal))
                {
                    throw Invalid(fileOnly
                        ? $"A replace takes only the file part, not '{partName}'. Change the name or metadata with an update."
                        : $"An upload takes the parts file, name, metadata and owner_id, not '{partName}'.");
                }

                if (texts.ContainsKey(partName))
                {
                    throw Invalid($"The part '{partName}' was sent twice.");
                }

                var (text, used) = await ReadTextAsync(section.Body, MaxTextBytes - textBytes, partName, cancellationToken).ConfigureAwait(false);
                textBytes += used;
                texts[partName] = text;
            }
        }
        catch (InvalidDataException exception)
        {
            await DiscardAsync(blobs, blob).ConfigureAwait(false);
            throw Invalid($"The body is not readable multipart/form-data: {exception.Message}");
        }
        catch (BlobTooLargeException)
        {
            await DiscardAsync(blobs, blob).ConfigureAwait(false);
            throw TooLarge(limit, source);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            await DiscardAsync(blobs, blob).ConfigureAwait(false);
            throw TooLarge(limit, source);
        }
        catch (IOException exception)
        {
            // The store wraps its own disk errors (BlobStoreUnavailableException), so an IOException here is the body
            // itself ending early: cut before its closing boundary, or the client went away (spec 0041, AC-7).
            await DiscardAsync(blobs, blob).ConfigureAwait(false);
            throw Invalid($"The body ended before its closing boundary: {exception.Message}");
        }
        catch
        {
            await DiscardAsync(blobs, blob).ConfigureAwait(false);
            throw;
        }

        if (blob is null)
        {
            throw Invalid("An upload needs one part named file holding the bytes.");
        }

        return new UploadParts(blob, fileName, declared, texts.GetValueOrDefault("name"), texts.GetValueOrDefault("metadata"), texts.GetValueOrDefault("owner_id"));
    }

    /// <summary>The 413 of AC-8: names the limit and its setting, and closes the connection (the rest of the body is not read).</summary>
    public static UploadRefusedException TooLarge(long limit, string source) =>
        new(new ApiException(StorageErrors.FileTooLarge,
            $"The file is over the limit of {limit} bytes for one upload, set by {source}.",
            headers: new Dictionary<string, string> { ["Connection"] = "close" }), "too_large");

    private static UploadRefusedException Invalid(string detail) =>
        new(new ApiException(StorageErrors.UploadInvalid, detail), "invalid");

    private static string BoundaryOf(string? contentType)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var media)
            || !media.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            throw Invalid("An upload is a multipart/form-data body with one part named file.");
        }

        var boundary = HeaderUtilities.RemoveQuotes(media.Boundary).Value;
        if (string.IsNullOrEmpty(boundary) || boundary.Length > MaxBoundaryLength)
        {
            throw Invalid($"The multipart boundary must be 1 to {MaxBoundaryLength} characters.");
        }

        return boundary;
    }

    private static string? FileNameOf(ContentDispositionHeaderValue disposition)
    {
        var star = disposition.FileNameStar.Value;
        if (!string.IsNullOrEmpty(star))
        {
            return star;
        }

        var plain = HeaderUtilities.RemoveQuotes(disposition.FileName).Value;
        return string.IsNullOrEmpty(plain) ? null : plain;
    }

    private static async Task<(string Text, int Bytes)> ReadTextAsync(Stream body, int room, string partName, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > room)
            {
                throw Invalid($"The text parts of an upload hold at most {MaxTextBytes} bytes in all.");
            }

            buffer.Write(chunk, 0, read);
        }

        try
        {
            var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            return (text, (int)buffer.Length);
        }
        catch (DecoderFallbackException)
        {
            throw Invalid($"The part '{partName}' is not UTF-8 text.");
        }
    }

    private static async Task DiscardAsync(IBlobStore blobs, StagedBlob? blob)
    {
        if (blob is not null)
        {
            await blobs.DiscardAsync(blob).ConfigureAwait(false);
        }
    }
}
