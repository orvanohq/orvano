using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.DryRun;
using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Api.DryRun;

/// <summary>
/// Stage 10 (spec 0006, "Dry run"): for a <c>POST</c>, <c>PATCH</c> or <c>DELETE</c> under <c>/v1</c> with
/// <c>Orvano-Dry-Run: true</c>, runs the real endpoint with the dry run on, then answers <c>200</c> with the
/// envelope. A failure passes through as the real call's problem.
/// </summary>
internal sealed class DryRunMiddleware(RequestDelegate next, ApiMetrics metrics)
{
    public async Task InvokeAsync(HttpContext context, DryRunContext dryRun)
    {
        var request = context.Request;
        if (!ApiPaths.IsV1(request.Path) || !ApiPaths.IsMutating(request.Method)
            || !request.Headers.TryGetValue(ApiHeaders.DryRun, out var values))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var value = values.Count == 1 ? values[0] : null;
        if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (!string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
        {
            await ProblemWriter.For(context).WriteAsync(context, PlatformErrors.DryRunInvalid, "The Orvano-Dry-Run header must be true or false.").ConfigureAwait(false);
            return;
        }

        dryRun.Activate();
        metrics.DryRun();

        var response = context.Response;
        response.OnStarting(() =>
        {
            response.Headers[ApiHeaders.DryRun] = "true";
            return Task.CompletedTask;
        });

        var original = response.Body;
        using var buffer = new MemoryStream();
        response.Body = buffer;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            response.Body = original;
        }

        if (response.StatusCode is < 200 or >= 300)
        {
            buffer.Position = 0;
            await buffer.CopyToAsync(original, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var envelope = new DryRunResult(
            DryRun: true,
            Status: response.StatusCode,
            Result: ResultOf(response.ContentType, buffer),
            Effects: new DryRunEffects(dryRun.Events, dryRun.Sql, dryRun.Files));

        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/json";
        response.ContentLength = null;
        response.Headers.Remove(ApiHeaders.Location);
        await JsonSerializer.SerializeAsync(original, envelope, OrvanoJsonContext.Default.DryRunResult, context.RequestAborted).ConfigureAwait(false);
    }

    private static JsonElement? ResultOf(string? contentType, MemoryStream buffer)
    {
        if (buffer.Length == 0 || contentType is null || !IsJson(contentType))
        {
            return null;
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    private static bool IsJson(string contentType)
    {
        var media = contentType.Split(';')[0].Trim();
        return media.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || media.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }
}
