using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;

namespace Orvano.Modules.Functions.CallKeys;

/// <summary>The function key a <c>/v1</c> request was made with, for <c>function.invoke</c>'s depth and parent run (spec 0062, AC-8).</summary>
internal sealed record FunctionKeyCaller(FunctionKey Key);

/// <summary>
/// Sets a function key caller (spec 0062, AC-7) at <c>Identify</c> order 165, after agent tokens (160). A refused key leaves a
/// <see cref="RejectedCredential"/> for Auth's <c>Authorize</c>, like every identify stage.
/// </summary>
internal sealed class FunctionKeyIdentifyStage(RequestDelegate next, FunctionKeyCheck check)
{
    public async Task InvokeAsync(HttpContext context, TenantContextHolder tenant)
    {
        if (ApiPaths.MatchedV1Endpoint(context) is not { } endpoint
            || tenant.IsSet
            || BearerCredential.Read(context.Request, FunctionKey.Prefix) is not { } token
            || endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var outcome = check.Check(token);
        if (outcome.Key is not { } key)
        {
            context.Features.Set(new RejectedCredential(outcome.Error!, outcome.Detail!));
            await next(context).ConfigureAwait(false);
            return;
        }

        tenant.Set(new Actor(ActorType.Function, key.FunctionId.Value, key.FunctionName), key.OrganizationId, key.ProjectId);

        // Spec 0064, AC-11: the events this request writes carry the key's run and depth.
        tenant.SetCallChain(new CallChain(key.RunId.Value, key.Depth));
        context.Features.Set(new CallerScopes(FunctionKey.Scopes.ToHashSet(StringComparer.Ordinal)));
        context.Features.Set(new FunctionKeyCaller(key));
        await next(context).ConfigureAwait(false);
    }
}
