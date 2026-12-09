using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Ai.AgentTokens.Identify;

/// <summary>
/// Stage 6, order 160, after the key stage and before the project stage (spec 0033, "Agent identify"): turns
/// <c>Authorization: Bearer ora_…</c> into an agent caller that carries its organization, project, scopes, its issuer's
/// live role and its dry run flag. It answers nothing itself; a refused token leaves a <see cref="RejectedCredential"/>
/// that Auth's <c>Authorize</c> answers after the rate limit has counted the request. A caller already set, an
/// anonymous endpoint, and any other bearer token pass untouched.
/// </summary>
internal sealed partial class AgentTokenIdentifyStage(
    RequestDelegate next,
    AgentTokenLookup lookup,
    AgentTokenTouch touch,
    IMembershipDirectory members,
    [FromKeyedServices(RejectionLimiter.AgentTokens)] RejectionLimiter limiter,
    AiMetrics metrics,
    IOptions<AiOptions> options,
    TimeProvider time,
    ILogger<AgentTokenIdentifyStage> logger)
{
    public async Task InvokeAsync(HttpContext context, TenantContextHolder tenant)
    {
        if (ApiPaths.MatchedV1Endpoint(context) is not { } endpoint
            || tenant.IsSet
            || endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null
            || BearerCredential.Read(context.Request, AgentTokenSecret.Prefix) is not { } token)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (!AgentTokenSecret.TryParse(token, out var secret))
        {
            // A wrong form costs no database read, and the limiter neither checks nor counts it.
            Reject(context, CredentialErrors.AgentTokenInvalid, "The Authorization header holds no valid Orvano agent token.", "invalid");
            await next(context).ConfigureAwait(false);
            return;
        }

        var clientIp = tenant.ClientIp;
        if (!limiter.Allows(clientIp))
        {
            Reject(context, CredentialErrors.AgentTokenLookupsLimited, "Too many unknown agent tokens from this address. Wait and try again.", "limited",
                new Dictionary<string, string> { [ApiHeaders.RetryAfter] = limiter.SecondsToWindowEnd().ToString(CultureInfo.InvariantCulture) });
            await next(context).ConfigureAwait(false);
            return;
        }

        var now = time.GetUtcNow();
        FoundAgentToken? found;
        AccountMembership? membership = null;
        try
        {
            found = await lookup.FindAsync(secret.Hash, context.RequestAborted).ConfigureAwait(false);
            if (found is not null && AgentTokenStatuses.Of(found.RevokedAt, found.ExpiresAt, now) == AgentTokenStatus.Live)
            {
                membership = await members.FindByAccountAsync(found.IssuedBy, context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (DatabaseFailures.IsTransient(exception))
        {
            LogLookupFailed(logger, exception);
            throw new ApiException(PlatformErrors.ServiceUnavailable, "The agent token could not be checked.",
                headers: new Dictionary<string, string> { [ApiHeaders.RetryAfter] = "5" });
        }

        if (found is null)
        {
            limiter.Rejected(clientIp);
            Reject(context, CredentialErrors.AgentTokenInvalid, "No agent token of this server has this value.", "invalid");
            await next(context).ConfigureAwait(false);
            return;
        }

        switch (AgentTokenStatuses.Of(found.RevokedAt, found.ExpiresAt, now))
        {
            case AgentTokenStatus.Revoked:
                Reject(context, CredentialErrors.AgentTokenRevoked, $"The agent token {found.Id} was revoked.", "revoked");
                await next(context).ConfigureAwait(false);
                return;
            case AgentTokenStatus.Expired:
                Reject(context, CredentialErrors.AgentTokenExpired,
                    $"The agent token {found.Id} expired at {found.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}.", "expired");
                await next(context).ConfigureAwait(false);
                return;
        }

        if (membership is null || membership.OrganizationId != found.OrganizationId || !ApiRoles.TryParse(membership.Role, out var role))
        {
            Reject(context, CredentialErrors.AgentTokenIssuerInactive,
                $"The person who issued the agent token {found.Id} is no longer a member of its organization.", "issuer_inactive");
            await next(context).ConfigureAwait(false);
            return;
        }

        tenant.Set(new Actor(ActorType.Agent, found.Id.Value, found.Name), found.OrganizationId, found.ProjectId);
        context.Features.Set(new CallerScopes(found.Scopes.ToHashSet(StringComparer.Ordinal)));
        context.Features.Set(new CallerRole(role));
        context.Features.Set(new AgentCaller(found.Id, found.IssuedBy, found.DryRunOnly, found.ExpiresAt));

        // Before Authorize, so a live token refused later (scope, surface, role, rate limit) is still recorded as used.
        var staleBefore = now - options.Value.AgentTokens.LastUsedInterval;
        if (found.LastUsedAt is null || found.LastUsedAt < staleBefore)
        {
            try
            {
                await touch.TouchAsync(found.ProjectId, found.Id, now, staleBefore, context.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception exception) when (DatabaseFailures.IsTransient(exception))
            {
                LogTouchFailed(logger, exception);
            }
        }

        await next(context).ConfigureAwait(false);
    }

    private void Reject(HttpContext context, ErrorDefinition error, string detail, string reason, IReadOnlyDictionary<string, string>? headers = null)
    {
        context.Features.Set(new RejectedCredential(error, detail, headers));
        metrics.Rejected(reason);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "An agent token could not be checked; answering service.unavailable")]
    private static partial void LogLookupFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An agent token's last use could not be recorded")]
    private static partial void LogTouchFailed(ILogger logger, Exception exception);
}
