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
/// that copy in <c>Request.Body</c>. An endpoint with a <see cref="BodyAdmissionMetadata"/> decides first whether the body is
/// read at all, from which budget and for how long; what the body took from it is given back when the request ends.
/// </summary>
internal sealed class JsonBodyMiddleware(RequestDelegate next, IOptions<ApiOptions> options, TimeProvider time)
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

        var admission = context.GetEndpoint()?.Metadata.GetMetadata<BodyAdmissionMetadata>() is { } asks
            ? await asks.Admit(context).ConfigureAwait(false)
            : null;
        if (admission?.Refusal is { } refusal)
        {
            await refusal.ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        using var reservation = admission?.Reservation;
        var (body, end) = await BodyReader.ReadAsync(request.Body, limit, reservation, admission?.Timeout, time, context.RequestAborted).ConfigureAwait(false);
        if (body is null)
        {
            await (end switch
            {
                BodyReadEnd.NoRoom => admission!.NoRoom!.ExecuteAsync(context),
                BodyReadEnd.TooSlow => BodyReader.TooSlowAsync(context, admission!.Timeout!.Value),
                _ => TooLargeAsync(context, tooLarge, limit),
            }).ConfigureAwait(false);
            return;
        }

        context.Features.Set(new BufferedBodyFeature(body));
        request.Body = new MemoryStream(body, writable: false);
        await next(context).ConfigureAwait(false);
    }

    private static Task TooLargeAsync(HttpContext context, ErrorDefinition error, long limit) =>
        ProblemWriter.For(context).WriteAsync(context, error, $"The body is over the limit of {limit} bytes.");
}
