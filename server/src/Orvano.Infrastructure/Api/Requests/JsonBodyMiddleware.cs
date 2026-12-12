using System.Buffers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Api.Requests;

/// <summary>The whole request body, read into memory by stage 9. The idempotency hash and the JSON failure rules read it.</summary>
public sealed record BufferedBodyFeature(ReadOnlyMemory<byte> Body);

/// <summary>
/// Stage 9: under <c>/v1</c>, for a request with a body and an endpoint with no size limit of its own, refuses a body
/// over <c>Api:MaxJsonBodyBytes</c> (or the endpoint's <see cref="JsonBodyLimitMetadata"/>) with <c>request.too_large</c>
/// (or the endpoint's own error), else reads the whole body into memory and puts
/// that copy in <c>Request.Body</c>.
/// </summary>
internal sealed class JsonBodyMiddleware(RequestDelegate next, IOptions<ApiOptions> options)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!ApiPaths.IsV1(request.Path)
            || context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != true
            || context.GetEndpoint()?.Metadata.GetMetadata<IRequestSizeLimitMetadata>() is not null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var own = context.GetEndpoint()?.Metadata.GetMetadata<JsonBodyLimitMetadata>();
        var limit = own?.MaxBytes ?? options.Value.MaxJsonBodyBytes;
        var tooLarge = own?.TooLarge ?? PlatformErrors.RequestTooLarge;
        if (request.ContentLength > limit)
        {
            await TooLargeAsync(context, tooLarge, limit).ConfigureAwait(false);
            return;
        }

        if (own is not null && context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } server && server.MaxRequestBodySize < limit)
        {
            server.MaxRequestBodySize = limit;
        }

        var body = await ReadAsync(request.Body, limit, context.RequestAborted).ConfigureAwait(false);
        if (body is null)
        {
            await TooLargeAsync(context, tooLarge, limit).ConfigureAwait(false);
            return;
        }

        context.Features.Set(new BufferedBodyFeature(body));
        request.Body = new MemoryStream(body, writable: false);
        await next(context).ConfigureAwait(false);
    }

    // Null when the body passes the limit.
    private static async Task<byte[]?> ReadAsync(Stream source, long limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while ((read = await source.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > limit)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        return buffer.ToArray();
    }

    private static Task TooLargeAsync(HttpContext context, ErrorDefinition error, long limit) =>
        ProblemWriter.For(context).WriteAsync(context, error, $"The body is over the limit of {limit} bytes.");
}
