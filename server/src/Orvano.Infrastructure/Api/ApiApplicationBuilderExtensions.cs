using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.InProcess;
using Orvano.Infrastructure.Api.RateLimiting;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Api.Validation;
using Orvano.Infrastructure.Core;

namespace Orvano.Infrastructure.Api;

/// <summary>Adds the shared pipeline and the <c>/v1</c> group (spec 0006, "The pipeline").</summary>
public static class ApiApplicationBuilderExtensions
{
    /// <summary>
    /// Adds stages 1 to 11 (and 5a, CORS, spec 0012) in their fixed order. Call it before anything else that answers requests; nothing may sit
    /// between its stages. Also checks the error and event catalogs, so a bad or repeated code or event type stops startup.
    /// </summary>
    public static IApplicationBuilder UseOrvanoApi(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        _ = app.ApplicationServices.GetRequiredService<ErrorCatalog>();
        _ = app.ApplicationServices.GetRequiredService<EventCatalog>();
        var stages = app.ApplicationServices.GetServices<ApiStageRegistration>().OrderBy(s => s.Order).ToList();

        app.UseMiddleware<ProxyHostsMiddleware>();          // before 1, spec 0101: only a named proxy may forward
        app.UseForwardedHeaders();                          // 1
        app.UseMiddleware<SandboxSourceMiddleware>();       // after 1, spec 0101: the project a sandbox call came from

        // Spec 0076: a host a module claims (the sites domain) leaves here, with stages 2 to 4 and its own handler only.
        foreach (var branch in app.ApplicationServices.GetServices<HostBranchRegistration>())
        {
            app.MapWhen(branch.Matches, hosted =>
            {
                var marker = new HostBranchRequest(branch.Name);
                hosted.Use((context, next) =>
                {
                    context.Features.Set(marker);
                    return next(context);
                });
                hosted.UseMiddleware<RequestContextMiddleware>();   // 2
                hosted.UseExceptionHandler();                       // 3
                hosted.UseMiddleware<StatusProblemsMiddleware>();   // 4
                branch.Configure(hosted);
            });
        }

        UseStages(app, stages, inProcess: false);

        // Spec 0035: the same stages again, from stage 2 on, for requests the MCP server runs inside the process. Built on
        // first use, after every endpoint is mapped; it shares the host's routes.
        var routes = app as IEndpointRouteBuilder
            ?? (app.Properties.TryGetValue(GlobalRouteBuilderKey, out var global) ? global as IEndpointRouteBuilder : null);
        if (routes is not null && app.ApplicationServices.GetService<InProcessApi>() is { } inProcess)
        {
            inProcess.Attach(() =>
            {
                var branch = app.New();
                branch.Properties[GlobalRouteBuilderKey] = routes;
                UseStages(branch, stages, inProcess: true);
                branch.UseEndpoints(_ => { });
                return branch.Build();
            });
        }

        return app;
    }

    // The key WebApplication keeps its own route builder under; a branch from New() drops it.
    private const string GlobalRouteBuilderKey = "__GlobalEndpointRouteBuilder";

    // Stages 2 to 11. An in process branch also refuses, right after routing, an endpoint other than the operation the
    // request was sent for, so a tool can only ever reach its own operation.
    private static void UseStages(IApplicationBuilder app, IReadOnlyList<ApiStageRegistration> stages, bool inProcess)
    {
        app.UseMiddleware<RequestContextMiddleware>();      // 2
        app.UseExceptionHandler();                          // 3
        app.UseMiddleware<StatusProblemsMiddleware>();      // 4
        app.UseRouting();                                   // 5
        if (inProcess)
        {
            app.UseMiddleware<InProcessOperationCheck>();
        }
        else
        {
            // Spec 0105: with a console address set, each host answers only its own routes. An in process call was let in
            // by its outer request.
            app.UseMiddleware<ConsoleHostMiddleware>();
        }

        foreach (var stage in stages.Where(s => s.Stage == ApiStage.Cors))
        {
            stage.Configure(app);                           // 5a
        }

        foreach (var stage in stages.Where(s => s.Stage == ApiStage.Identify))
        {
            stage.Configure(app);                           // 6
        }

        app.UseMiddleware<RateLimitMiddleware>();           // 7
        foreach (var stage in stages.Where(s => s.Stage == ApiStage.Authorize))
        {
            stage.Configure(app);                           // 8
        }

        app.UseMiddleware<JsonBodyMiddleware>();            // 9
        app.UseMiddleware<DryRunMiddleware>();              // 10
        app.UseMiddleware<IdempotencyMiddleware>();         // 11
    }

    /// <summary>
    /// The <c>/v1</c> route group, with the validation filter, holding the three contract endpoints (spec 0007) and
    /// every endpoint registered with <c>AddV1Endpoints</c>. A module maps its paths relative to the group.
    /// </summary>
    public static RouteGroupBuilder MapV1(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var group = endpoints.MapGroup(ApiPaths.V1);
        group.AddEndpointFilterFactory(ValidationFilter.Create);
        ContractEndpoints.Map(group);
        foreach (var registration in endpoints.ServiceProvider.GetServices<V1EndpointRegistration>())
        {
            registration.Map(group);
        }

        return group;
    }
}
