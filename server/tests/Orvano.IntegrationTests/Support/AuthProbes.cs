using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;

namespace Orvano.IntegrationTests;

/// <summary>
/// Probes that are not anonymous, one per surface, for the deny by default and surface rules of spec 0010 (AC-11,
/// AC-12), and with a role mark each for the role steps of spec 0011 (AC-2). <c>/v1/secured/unmarked</c> carries no
/// access mark on purpose. Hidden from the contract, so they need no contract cases.
/// </summary>
public static class AuthProbes
{
    public static void Register(IServiceCollection services) => services.AddV1Endpoints(Map);

    private static void Map(RouteGroupBuilder v1)
    {
        var secured = v1.MapGroup("/secured").ExcludeFromDescription();
        secured.MapGet("/client", () => Results.Ok(new { ok = true })).WithSurface(ApiSurface.Client);
        secured.MapGet("/server", () => Results.Ok(new { ok = true })).WithSurface(ApiSurface.Server);
        secured.MapGet("/management", () => Results.Ok(new { ok = true })).WithSurface(ApiSurface.Management).RequiresRole(ApiRole.Viewer);
        secured.MapPost("/management", () => Results.Ok(new { ok = true })).WithSurface(ApiSurface.Management).RequiresRole(ApiRole.Developer);
        secured.MapGet("/admin", () => Results.Ok(new { ok = true })).WithSurface(ApiSurface.Management).RequiresRole(ApiRole.Admin);
        secured.MapPost("/admin", () => Results.Ok(new { ok = true })).WithSurface(ApiSurface.Management).RequiresRole(ApiRole.Admin);
        secured.MapGet("/unmarked", () => Results.Ok(new { ok = true })).WithSurface(ApiSurface.Management);
    }
}
