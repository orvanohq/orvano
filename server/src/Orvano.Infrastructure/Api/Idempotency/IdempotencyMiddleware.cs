using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.RateLimiting;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Api.Idempotency;

/// <summary>
/// Stage 11 (spec 0006, "Idempotency"): for a <c>POST</c>, <c>PATCH</c> or <c>DELETE</c> under <c>/v1</c> with
/// <c>Idempotency-Key</c>, outside a dry run, claims the key, replays a saved answer, or refuses; after the endpoint
/// runs, saves a <c>2xx</c> or frees the key. An endpoint marked <c>IgnoresIdempotencyKey</c> skips all of it (spec 0016).
/// </summary>
internal sealed partial class IdempotencyMiddleware(
    RequestDelegate next,
    IdempotencyStore store,
    IIdempotencyFaults faults,
    TimeProvider time,
    IOptions<ApiOptions> options,
    ApiMetrics metrics,
    MasterKeyring keyring,
    ILogger<IdempotencyMiddleware> logger)
{
    public const int MaxKeyLength = 255;

    private const string UnavailableDetail = "The first request with this key made its change, but its response cannot be replayed.";
    private const string SecretHint = "The response held a secret that is shown only once. Create a new one if you lost it.";

    public async Task InvokeAsync(HttpContext context, TenantContextHolder tenant, IdempotencyClaim claim, IDryRunContext dryRun)
    {
        var request = context.Request;
        if (!ApiPaths.IsV1(request.Path) || !ApiPaths.IsMutating(request.Method) || dryRun.Active
            || !request.Headers.TryGetValue(ApiHeaders.IdempotencyKey, out var values)
            || context.GetEndpoint()?.Metadata.GetMetadata<IgnoresIdempotencyKeyMetadata>() is not null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var writer = ProblemWriter.For(context);
        if (values.Count != 1 || !IsValidKey(values[0]))
        {
            await writer.WriteAsync(context, PlatformErrors.IdempotencyKeyInvalid, "The Idempotency-Key header must be one value of 1 to 255 visible ASCII characters.").ConfigureAwait(false);
            return;
        }

        var key = values[0]!;
        var secret = context.GetEndpoint()?.Metadata.GetMetadata<SecretResponseMetadata>() is not null;
        var settings = options.Value.Idempotency;
        var now = time.GetUtcNow();

        ClaimOutcome outcome;
        try
        {
            var requestHash = RequestHashOf(context, keyring);
            outcome = await store.ClaimAsync(ScopeOf(context, tenant, requestHash), key, requestHash, now, settings, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsTimeout(exception))
        {
            metrics.Idempotency("in_progress");
            await writer.WriteAsync(context, PlatformErrors.IdempotencyInProgress, "The key could not be claimed in time.",
                headers: OrvanoExceptionHandler.RetryAfterOne).ConfigureAwait(false);
            return;
        }
        catch (Exception exception) when (exception is DatabaseNotReadyException or NpgsqlException or System.Net.Sockets.SocketException)
        {
            LogClaimFailed(logger, exception);
            await writer.WriteAsync(context, OrvanoExceptionHandler.ServiceUnavailable("The idempotency key could not be checked.")).ConfigureAwait(false);
            return;
        }

        switch (outcome)
        {
            case ClaimOutcome.Replay replay:
                metrics.Idempotency("replayed");
                await ReplayAsync(context, replay).ConfigureAwait(false);
                return;
            case ClaimOutcome.Unavailable:
                metrics.Idempotency("unavailable");
                await writer.WriteAsync(context, PlatformErrors.IdempotencyResponseUnavailable, UnavailableDetail, secret ? SecretHint : null).ConfigureAwait(false);
                return;
            case ClaimOutcome.Reused:
                metrics.Idempotency("key_reused");
                await writer.WriteAsync(context, PlatformErrors.IdempotencyKeyReused, "This key was already used for a different request.").ConfigureAwait(false);
                return;
            case ClaimOutcome.InProgress:
                metrics.Idempotency("in_progress");
                await writer.WriteAsync(context, PlatformErrors.IdempotencyInProgress, "The first request with this key is still running.",
                    headers: OrvanoExceptionHandler.RetryAfterOne).ConfigureAwait(false);
                return;
            case ClaimOutcome.Claimed claimed:
                metrics.Idempotency("claimed");
                await RunAsync(context, tenant, claim, claimed, secret, settings).ConfigureAwait(false);
                return;
        }
    }

    private async Task RunAsync(HttpContext context, TenantContextHolder tenant, IdempotencyClaim claim, ClaimOutcome.Claimed claimed, bool secret, IdempotencyOptions settings)
    {
        claim.Set(claimed.Id, claimed.Token);
        var response = context.Response;
        var original = response.Body;
        await using var copy = new CopyingStream(original, settings.MaxStoredBodyBytes);
        response.Body = copy;

        using var heartbeat = context.GetEndpoint()?.Metadata.GetMetadata<StreamedBodyMetadata>() is null
            ? null
            : KeepClaimAlive(claimed, settings);
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch
        {
            response.Body = original;
            await FinishAsync(succeeded: false, () => store.ReleaseAsync(claimed.Id, claimed.Token, CancellationToken.None)).ConfigureAwait(false);
            throw;
        }

        response.Body = original;
        if (response.StatusCode is >= 200 and < 300)
        {
            var withheld = secret || !tenant.IsSet || copy.Overflowed;
            await FinishAsync(succeeded: true, () => store.CompleteAsync(
                claimed.Id, claimed.Token, response.StatusCode, response.ContentType, response.Headers.Location.ToString() is { Length: > 0 } location ? location : null,
                copy.Length == 0 ? null : copy.ToArray(), withheld,
                response.Headers.RetryAfter.ToString() is { Length: > 0 } retryAfter ? retryAfter : null, CancellationToken.None)).ConfigureAwait(false);
        }
        else
        {
            await FinishAsync(succeeded: false, () => store.ReleaseAsync(claimed.Id, claimed.Token, CancellationToken.None)).ConfigureAwait(false);
        }
    }

    // Spec 0041: while a streamed body is read, move the claim's lock forward every third of ClaimLock, so a retry
    // waits as idempotency.in_progress instead of taking the claim over. Disposing the timer stops it.
    private ITimer KeepClaimAlive(ClaimOutcome.Claimed claimed, IdempotencyOptions settings)
    {
        var period = settings.ClaimLock / 3;
        return time.CreateTimer(_ => _ = ExtendOnceAsync(claimed, settings), null, period, period);
    }

    private async Task ExtendOnceAsync(ClaimOutcome.Claimed claimed, IdempotencyOptions settings)
    {
        try
        {
            await store.ExtendAsync(claimed.Id, claimed.Token, time.GetUtcNow() + settings.ClaimLock, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or DatabaseNotReadyException or System.Net.Sockets.SocketException)
        {
            LogExtendFailed(logger, exception);
        }
    }

    // A failed finish never changes the response: it is logged, and the key is left for the claim rules to sort out.
    private async Task FinishAsync(bool succeeded, Func<Task> statement)
    {
        try
        {
            if (!await faults.BeforeFinishAsync(succeeded).ConfigureAwait(false))
            {
                return;
            }

            await statement().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogFinishFailed(logger, exception);
        }
    }

    private static async Task ReplayAsync(HttpContext context, ClaimOutcome.Replay replay)
    {
        var response = context.Response;
        response.StatusCode = replay.Status;
        if (replay.ContentType is not null)
        {
            response.ContentType = replay.ContentType;
        }

        if (replay.Location is not null)
        {
            response.Headers.Location = replay.Location;
        }

        if (replay.RetryAfter is not null)
        {
            response.Headers.RetryAfter = replay.RetryAfter;
        }

        response.Headers[ApiHeaders.IdempotencyReplayed] = "true";
        if (replay.Body is { Length: > 0 } body)
        {
            response.ContentLength = body.Length;
            await response.Body.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
        }
    }

    internal static bool IsValidKey(string? key) =>
        key is { Length: > 0 and <= MaxKeyLength } && key.All(c => c is >= '!' and <= '~');

    // Many people share an address, so a caller with no credential owns a key only together with the exact request it
    // sent (spec 0101, AC-9): another person's request with the same key is a request of its own.
    internal static byte[] ScopeOf(HttpContext context, TenantContextHolder tenant, byte[] requestHash)
    {
        if (!tenant.IsSet)
        {
            var headers = context.Request.Headers;
            return SHA256.HashData(Encoding.UTF8.GetBytes(
                $"anonymous\n{CallerKeys.ForAddress(tenant.ClientIp)}\n{headers[ApiHeaders.Project]}\n{headers.ContentType}\n{Convert.ToHexStringLower(requestHash)}"));
        }

        var actor = tenant.Actor;
        var id = actor.Type == ActorType.System ? "-" : actor.Id?.ToString() ?? "-";
        return SHA256.HashData(Encoding.UTF8.GetBytes($"{actor.Type.ToName()}\n{id}\n{tenant.ProjectId?.ToString() ?? "-"}"));
    }

    // Spec 0006 as amended by spec 0009: HMAC-SHA256 keyed from the current master key, not a plain hash, so a body
    // that holds a password cannot be brute forced from a database dump.
    internal static byte[] RequestHashOf(HttpContext context, MasterKeyring keyring)
    {
        var request = context.Request;
        using var hash = keyring.CreateRequestHash();
        hash.AppendData(Encoding.UTF8.GetBytes($"{request.Method}\n{request.PathBase + request.Path}\n{request.QueryString.Value}\n"));
        if (context.Features.Get<BufferedBodyFeature>() is { } buffered)
        {
            hash.AppendData(buffered.Body.Span);
        }
        else
        {
            hash.AppendData(Encoding.UTF8.GetBytes(request.Headers.ContentLength?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""));
        }

        return hash.GetHashAndReset();
    }

    private static bool IsTimeout(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is TimeoutException || current is NpgsqlException { IsTransient: true } && current.InnerException is TimeoutException)
            {
                return true;
            }
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "An idempotency key could not be claimed; answering service.unavailable")]
    private static partial void LogClaimFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An idempotency key could not be finished; the response is unchanged")]
    private static partial void LogFinishFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An idempotency key's claim could not be extended while a streamed body was read")]
    private static partial void LogExtendFailed(ILogger logger, Exception exception);
}

/// <summary>Writes through to the response and keeps a copy of the first bytes, up to a limit.</summary>
internal sealed class CopyingStream(Stream inner, int limit) : Stream
{
    private readonly MemoryStream _copy = new();

    public bool Overflowed { get; private set; }

    public override long Length => _copy.Length;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Position { get => _copy.Length; set => throw new NotSupportedException(); }

    public byte[] ToArray() => _copy.ToArray();

    public override void Write(byte[] buffer, int offset, int count)
    {
        Keep(buffer.AsSpan(offset, count));
        inner.Write(buffer, offset, count);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Keep(buffer.Span);
        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _copy.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Keep(ReadOnlySpan<byte> data)
    {
        if (Overflowed)
        {
            return;
        }

        if (_copy.Length + data.Length > limit)
        {
            Overflowed = true;
            _copy.SetLength(0);
            return;
        }

        _copy.Write(data);
    }
}
