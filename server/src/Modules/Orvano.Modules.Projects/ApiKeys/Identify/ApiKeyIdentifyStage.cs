using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;

namespace Orvano.Modules.Projects.ApiKeys.Identify;

/// <summary>
/// Stage 6, order 150, between Auth's and the project stage (spec 0013, "Key identify"): turns
/// <c>Authorization: Bearer ork_…</c> into a caller that carries its organization, project and scopes. It answers
/// nothing itself; a refused key leaves a <see cref="RejectedCredential"/> that Auth's <c>Authorize</c> answers after the
/// rate limit has counted the request. A session already set, an anonymous endpoint, and any other bearer token pass
/// untouched. The checks themselves are <see cref="ApiKeyCheck"/>, which the realtime socket shares (spec 0042).
/// </summary>
internal sealed partial class ApiKeyIdentifyStage(
    RequestDelegate next,
    ApiKeyCheck check,
    ApiKeyTouch touch,
    IOptions<ProjectsOptions> options,
    TimeProvider time,
    ILogger<ApiKeyIdentifyStage> logger)
{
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

        var outcome = await check.CheckAsync(token, tenant.ClientIp, context.RequestAborted).ConfigureAwait(false);
        if (outcome.Key is not { } key)
        {
            context.Features.Set(new RejectedCredential(outcome.Error!, outcome.Detail!, outcome.Headers));
            await next(context).ConfigureAwait(false);
            return;
        }

        var now = time.GetUtcNow();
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
    internal static string? ReadToken(HttpRequest request) => BearerCredential.Read(request, ApiKeySecret.Prefix);

    private static bool IsDatabaseFailure(Exception exception) => DatabaseFailures.IsTransient(exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An API key's last use could not be recorded")]
    private static partial void LogTouchFailed(ILogger logger, Exception exception);
}
