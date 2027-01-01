using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Npgsql;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Projects.ApiKeys.Identify;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.ApiKeys.Forwarding;

/// <summary>A refused forwarding key or header pair, left for <see cref="ForwardingRefusalStage"/> (spec 0026, AC-14).</summary>
internal sealed record RefusedForwarding(RejectedCredential Refusal);

/// <summary>
/// Stage 6, order 50, after the test hosts' stage and before Auth's (spec 0026, "Forwarding"): on a <c>client</c> or
/// <c>server</c> endpoint marked <c>RequiresProject</c> whose <c>Orvano-Project</c> parses, a request carrying
/// <c>Orvano-Forwarding-Key</c> and <c>Orvano-Client-Ip</c> is handled as coming from the forwarded address when a live
/// key of that project holding <c>auth.forward_client_ip</c> vouches for it. The caller is left alone. A refusal leaves
/// the real address in place and a <see cref="RefusedForwarding"/> that the Authorize stage answers after the rate limit
/// counted the real address. On any other endpoint, or without a usable <c>Orvano-Project</c>, both headers are ignored.
/// </summary>
internal sealed partial class ClientIpForwardingStage(
    RequestDelegate next,
    ApiKeyLookup lookup,
    ApiKeyTouch touch,
    [FromKeyedServices(RejectionLimiter.ApiKeys)] RejectionLimiter limiter,
    ProjectsMetrics metrics,
    IOptions<ProjectsOptions> options,
    TimeProvider time,
    ILogger<ClientIpForwardingStage> logger)
{
    // The longest IPv6 text form (an IPv4 tail included) is 45 characters.
    private const int MaxAddressLength = 45;

    public async Task InvokeAsync(HttpContext context, TenantContextHolder tenant)
    {
        var headers = context.Request.Headers;
        if (!headers.ContainsKey(ApiHeaders.ForwardingKey) && !headers.ContainsKey(ApiHeaders.ClientIp)
            || ApiPaths.MatchedV1Endpoint(context) is not { } endpoint
            || endpoint.Metadata.GetMetadata<SurfaceMetadata>()?.Surface is not (ApiSurface.Client or ApiSurface.Server)
            || endpoint.Metadata.GetMetadata<RequiresProjectMetadata>() is null
            || headers[ApiHeaders.Project] is not { Count: > 0 } projectValues
            || !OrvanoId.TryParse<ProjectId>(projectValues[0], out var projectId, out _))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (await CheckAsync(context, tenant, projectId).ConfigureAwait(false) is { } refusal)
        {
            context.Features.Set(new RefusedForwarding(refusal));
        }

        await next(context).ConfigureAwait(false);
    }

    private async Task<RejectedCredential?> CheckAsync(HttpContext context, TenantContextHolder tenant, ProjectId projectId)
    {
        var headers = context.Request.Headers;
        if (SingleValue(headers, ApiHeaders.ForwardingKey, ApiHeaders.ClientIp) is { } keyProblem)
        {
            return keyProblem;
        }

        if (SingleValue(headers, ApiHeaders.ClientIp, ApiHeaders.ForwardingKey) is { } ipProblem)
        {
            return ipProblem;
        }

        if (ParseAddress(headers[ApiHeaders.ClientIp][0]) is not { } forwarded)
        {
            return new RejectedCredential(PlatformErrors.RequestInvalid,
                $"The {ApiHeaders.ClientIp} header holds no IPv4 or IPv6 address. Send the address alone, with no port, brackets or zone.");
        }

        if (!ApiKeySecret.TryParse(headers[ApiHeaders.ForwardingKey][0], out var secret))
        {
            // A wrong form costs no database read, and the limiter neither checks nor counts it.
            return Refuse(CredentialErrors.ApiKeyInvalid, $"The {ApiHeaders.ForwardingKey} header holds no valid Orvano server key.", "invalid");
        }

        var realIp = tenant.ClientIp;
        if (!limiter.Allows(realIp, secret.Hash))
        {
            return Refuse(CredentialErrors.ApiKeyLookupsLimited, "Too many unknown API keys from this address. Wait and try again.", "limited",
                new Dictionary<string, string> { [ApiHeaders.RetryAfter] = limiter.SecondsToWindowEnd().ToString(CultureInfo.InvariantCulture) });
        }

        FoundApiKey? key;
        try
        {
            key = await lookup.FindAsync(secret.Hash, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsDatabaseFailure(exception))
        {
            var level = DatabaseFailures.LevelOf(exception);
            LogLookupFailed(logger, level, exception);
            throw new ApiException(PlatformErrors.ServiceUnavailable, "The forwarding key could not be checked.",
                headers: new Dictionary<string, string> { [ApiHeaders.RetryAfter] = "5" });
        }

        if (key is null)
        {
            limiter.Rejected(realIp, secret.Hash);
            return Refuse(CredentialErrors.ApiKeyInvalid, $"No key of this server has the secret in the {ApiHeaders.ForwardingKey} header.", "invalid");
        }

        var now = time.GetUtcNow();
        switch (ApiKeyStatuses.Of(key.RevokedAt, key.ExpiresAt, now))
        {
            case ApiKeyStatus.Revoked:
                limiter.Forget(secret.Hash);
                return Refuse(CredentialErrors.ApiKeyRevoked, $"The forwarding key {key.Id} was revoked.", "revoked");
            case ApiKeyStatus.Expired:
                limiter.Forget(secret.Hash);
                return Refuse(CredentialErrors.ApiKeyExpired,
                    $"The forwarding key {key.Id} expired at {key.ExpiresAt!.Value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}.", "expired");
        }

        limiter.Remember(secret.Hash);
        if (key.ProjectId != projectId)
        {
            return new RejectedCredential(CredentialErrors.ProjectMismatch,
                $"The forwarding key belongs to another project than the one in the {ApiHeaders.Project} header.");
        }

        if (!key.Scopes.Contains(ApiScopes.AuthForwardClientIp, StringComparer.Ordinal))
        {
            return new RejectedCredential(AccessErrors.ScopeRequired,
                $"The forwarding key {key.Id} lacks the scope {ApiScopes.AuthForwardClientIp}. Create a key with only that scope.");
        }

        tenant.ForwardClientIp(forwarded);
        context.Features.Set(new ForwardedClientIp(realIp, forwarded, key.Id));
        LogForwarded(logger, key.Id, realIp);

        var staleBefore = now - options.Value.ApiKeys.LastUsedInterval;
        if (key.LastUsedAt is null || key.LastUsedAt < staleBefore)
        {
            try
            {
                await touch.TouchAsync(key.ProjectId, key.Id, now, staleBefore, context.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsDatabaseFailure(exception))
            {
                LogTouchFailed(logger, exception);
            }
        }

        return null;
    }

    /// <summary>
    /// The end user's address: one IPv4 or IPv6 literal with no port, brackets or zone; an IPv4 mapped IPv6 address
    /// becomes its IPv4 form. <see langword="null"/> for anything else.
    /// </summary>
    internal static IPAddress? ParseAddress(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxAddressLength || !value.All(c => char.IsAsciiHexDigit(c) || c is '.' or ':')
            || !IPAddress.TryParse(value, out var address))
        {
            return null;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            // IPAddress.TryParse also takes short and octal forms ("1", "0x7f.1"); only the dotted quad it prints back is an address.
            return address.ToString() == value ? address : null;
        }

        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    private static RejectedCredential? SingleValue(IHeaderDictionary headers, string name, string other)
    {
        var values = headers[name];
        return values.Count switch
        {
            0 or 1 when StringValues.IsNullOrEmpty(values) => new RejectedCredential(PlatformErrors.RequestInvalid,
                $"The request has {other} without {name}. Send both headers or neither."),
            1 => null,
            _ => new RejectedCredential(PlatformErrors.RequestInvalid, $"The {name} header was sent more than once. Send it once."),
        };
    }

    private RejectedCredential Refuse(ErrorDefinition error, string detail, string reason, IReadOnlyDictionary<string, string>? headers = null)
    {
        metrics.ApiKeyRejected(reason);
        return new RejectedCredential(error, detail, headers);
    }

    private static bool IsDatabaseFailure(Exception exception) =>
        exception is NpgsqlException or SocketException or TimeoutException or DatabaseNotReadyException;

    [LoggerMessage(Level = LogLevel.Debug, Message = "The forwarding key {KeyId} vouched for the client address of a request from {RealClientIp}")]
    private static partial void LogForwarded(ILogger logger, ApiKeyId keyId, IPAddress? realClientIp);

    [LoggerMessage(Message = "A forwarding key could not be checked; answering service.unavailable")]
    private static partial void LogLookupFailed(ILogger logger, LogLevel level, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A forwarding key's last use could not be recorded")]
    private static partial void LogTouchFailed(ILogger logger, Exception exception);
}

/// <summary>
/// Stage 8, order 50, before Auth's Origin and CSRF checks (spec 0026, AC-14): answers a <see cref="RefusedForwarding"/>,
/// on anonymous endpoints too, after the rate limit counted the real address.
/// </summary>
internal sealed class ForwardingRefusalStage(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Features.Get<RefusedForwarding>() is not { } refused)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var refusal = refused.Refusal;
        await ProblemWriter.For(context).WriteAsync(context, refusal.Error, refusal.Detail, headers: refusal.Headers).ConfigureAwait(false);
    }
}
