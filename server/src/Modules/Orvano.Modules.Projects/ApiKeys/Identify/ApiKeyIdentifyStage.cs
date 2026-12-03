using System.Globalization;
using System.Net.Sockets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Projects.ApiKeys.Identify;

/// <summary>
/// Stage 6, order 150, between Auth's and the project stage (spec 0013, "Key identify"): turns
/// <c>Authorization: Bearer ork_…</c> into a caller that carries its organization, project and scopes. It answers
/// nothing itself; a refused key leaves a <see cref="RejectedCredential"/> that Auth's <c>Authorize</c> answers after the
/// rate limit has counted the request. A session already set, an anonymous endpoint, and any other bearer token pass
/// untouched.
/// </summary>
internal sealed partial class ApiKeyIdentifyStage(
    RequestDelegate next,
    ApiKeyLookup lookup,
    ApiKeyTouch touch,
    [FromKeyedServices(RejectionLimiter.ApiKeys)] RejectionLimiter limiter,
    ProjectsMetrics metrics,
    IOptions<ProjectsOptions> options,
    TimeProvider time,
    ILogger<ApiKeyIdentifyStage> logger)
{
    private const string Bearer = "Bearer ";

    public async Task InvokeAsync(HttpContext context, TenantContextHolder tenant)
    {
        if (ApiPaths.MatchedV1Endpoint(context) is not { } endpoint
            || tenant.IsSet
            || ReadToken(context.Request) is not { } token
            || endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (!ApiKeySecret.TryParse(token, out var secret))
        {
            // A wrong form costs no database read, and the limiter neither checks nor counts it.
            Reject(context, CredentialErrors.ApiKeyInvalid, "The Authorization header holds no valid Orvano server key.", "invalid");
            await next(context).ConfigureAwait(false);
            return;
        }

        var clientIp = tenant.ClientIp;
        if (!limiter.Allows(clientIp))
        {
            Reject(context, CredentialErrors.ApiKeyLookupsLimited, "Too many unknown API keys from this address. Wait and try again.", "limited",
                new Dictionary<string, string> { [ApiHeaders.RetryAfter] = limiter.SecondsToWindowEnd().ToString(CultureInfo.InvariantCulture) });
            await next(context).ConfigureAwait(false);
            return;
        }

        FoundApiKey? key;
        try
        {
            key = await lookup.FindAsync(secret.Hash, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsDatabaseFailure(exception))
        {
            LogLookupFailed(logger, exception);
            throw new ApiException(PlatformErrors.ServiceUnavailable, "The API key could not be checked.",
                headers: new Dictionary<string, string> { [ApiHeaders.RetryAfter] = "5" });
        }

        var now = time.GetUtcNow();
        if (key is null)
        {
            limiter.Rejected(clientIp);
            Reject(context, CredentialErrors.ApiKeyInvalid, "No key of this server has this secret.", "invalid");
            await next(context).ConfigureAwait(false);
            return;
        }

        switch (ApiKeyStatuses.Of(key.RevokedAt, key.ExpiresAt, now))
        {
            case ApiKeyStatus.Revoked:
                Reject(context, CredentialErrors.ApiKeyRevoked, $"The API key {key.Id} was revoked.", "revoked");
                await next(context).ConfigureAwait(false);
                return;
            case ApiKeyStatus.Expired:
                Reject(context, CredentialErrors.ApiKeyExpired,
                    $"The API key {key.Id} expired at {key.ExpiresAt!.Value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}.", "expired");
                await next(context).ConfigureAwait(false);
                return;
        }

        tenant.Set(new Actor(ActorType.ApiKey, key.Id.Value, key.Name), key.OrganizationId, key.ProjectId);
        context.Features.Set(new CallerScopes(key.Scopes.ToHashSet(StringComparer.Ordinal)));

        // Before Authorize, so a live key refused later (scope, surface, project, rate limit) is still recorded as used.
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

        await next(context).ConfigureAwait(false);
    }

    /// <summary>
    /// The token of exactly one <c>Authorization</c> value of the form <c>Bearer &lt;token&gt;</c> (the scheme in any
    /// case, one space), when it starts with <c>ork_</c>. Anything else is not a server key and belongs to other stages.
    /// </summary>
    internal static string? ReadToken(HttpRequest request)
    {
        if (request.Headers.Authorization is not { Count: 1 } values || values[0] is not { } value)
        {
            return null;
        }

        if (value.Length <= Bearer.Length || !value.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = value[Bearer.Length..];
        return token.StartsWith(ApiKeySecret.Prefix, StringComparison.Ordinal) && !token.Contains(' ', StringComparison.Ordinal) ? token : null;
    }

    private void Reject(HttpContext context, ErrorDefinition error, string detail, string reason, IReadOnlyDictionary<string, string>? headers = null)
    {
        context.Features.Set(new RejectedCredential(error, detail, headers));
        metrics.ApiKeyRejected(reason);
    }

    private static bool IsDatabaseFailure(Exception exception) =>
        exception is NpgsqlException or SocketException or TimeoutException or DatabaseNotReadyException;

    [LoggerMessage(Level = LogLevel.Warning, Message = "An API key could not be checked; answering service.unavailable")]
    private static partial void LogLookupFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An API key's last use could not be recorded")]
    private static partial void LogTouchFailed(ILogger logger, Exception exception);
}
