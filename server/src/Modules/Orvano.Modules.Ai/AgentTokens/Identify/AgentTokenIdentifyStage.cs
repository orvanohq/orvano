using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;

namespace Orvano.Modules.Ai.AgentTokens.Identify;

/// <summary>
/// Stage 6, order 160, after the key stage and before the project stage (spec 0033, "Agent identify"): turns
/// <c>Authorization: Bearer ora_…</c> into an agent caller that carries its organization, project, scopes, its issuer's
/// live role and its dry run flag. It answers nothing itself; a refused token leaves a <see cref="RejectedCredential"/>
/// that Auth's <c>Authorize</c> answers after the rate limit has counted the request. A caller already set, an
/// anonymous endpoint, and any other bearer token pass untouched. The checks themselves are <see cref="AgentTokenCheck"/>,
/// which the realtime socket shares (spec 0042).
/// </summary>
internal sealed partial class AgentTokenIdentifyStage(
    RequestDelegate next,
    AgentTokenCheck check,
    AgentTokenTouch touch,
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

        var outcome = await check.CheckAsync(token, tenant.ClientIp, context.RequestAborted).ConfigureAwait(false);
        if (outcome.Token is not { } checkedToken)
        {
            context.Features.Set(new RejectedCredential(outcome.Error!, outcome.Detail!, outcome.Headers));
            await next(context).ConfigureAwait(false);
            return;
        }

        var found = checkedToken.Token;
        var role = checkedToken.IssuerRole;
        var now = time.GetUtcNow();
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "An agent token's last use could not be recorded")]
    private static partial void LogTouchFailed(ILogger logger, Exception exception);
}
