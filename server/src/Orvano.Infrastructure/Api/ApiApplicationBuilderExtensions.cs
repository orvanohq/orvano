using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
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

        app.UseForwardedHeaders();                          // 1
        app.UseMiddleware<RequestContextMiddleware>();      // 2
        app.UseExceptionHandler();                          // 3
        app.UseMiddleware<StatusProblemsMiddleware>();      // 4
        app.UseRouting();                                   // 5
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
        return app;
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
