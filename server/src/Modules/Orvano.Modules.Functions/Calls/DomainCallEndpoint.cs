using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Functions.Functions;

namespace Orvano.Modules.Functions.Calls;

/// <summary>
/// The <c>function_domains</c> host branch (spec 0083, AC-9 and AC-10): a request whose <c>Host</c> is an active function
/// domain in the custom domain host set. It runs the call through <see cref="FnEndpoint.CallAsync"/>, the steps
/// <c>/fn</c> runs, with the project and function from the domain and the request's whole path. Nothing of the API is
/// reachable here.
/// </summary>
internal sealed class DomainCallEndpoint(ICustomDomainRoutes routes)
{
    /// <summary>The branch's matcher: a memory read only.</summary>
    public bool Matches(HttpContext context) => routes.Find(context.Request.Headers.Host) is { IsActiveFunction: true };

    public async Task HandleAsync(HttpContext context)
    {
        // The set may change between the match and here; a domain that is no longer an active function domain answers 404.
        if (routes.Find(context.Request.Headers.Host) is not { IsActiveFunction: true, FunctionId: { } functionId } route)
        {
            await NotFoundAsync(context, "").ConfigureAwait(false);
            return;
        }

        var directory = context.RequestServices.GetRequiredService<FunctionDirectory>();
        var names = await directory.NamesAsync(route.ProjectId, [functionId], context.RequestAborted).ConfigureAwait(false);
        if (!names.TryGetValue(functionId, out var name))
        {
            await NotFoundAsync(context, "").ConfigureAwait(false);
            return;
        }

        await FnEndpoint.CallAsync(context, route.ProjectId, name, FnEndpoint.RawPath(context.Request), onDomain: true).ConfigureAwait(false);
    }

    private static Task NotFoundAsync(HttpContext context, string name)
    {
        var problem = FunctionCalls.NotFound(name);
        return ProblemWriter.For(context).WriteAsync(context, problem.Error, problem.Detail);
    }
}
