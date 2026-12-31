using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Modules.Auth.Sessions;
using Orvano.Wire.Api;

namespace Orvano.IntegrationTests;

/// <summary>
/// Which route answers on which host when the console has an address of its own (spec 0105, AC-4, AC-7, AC-9), read from
/// every route the real host maps: the console host refuses by default, and only the console host signs people in.
/// </summary>
public sealed class HostMarkTests
{
    private static async Task<List<RouteEndpoint>> EndpointsAsync()
    {
        await using var host = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase);
        return [.. host.Services.GetRequiredService<IEnumerable<EndpointDataSource>>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()];
    }

    private static string PathOf(RouteEndpoint endpoint) => "/" + (endpoint.RoutePattern.RawText ?? "").TrimStart('/');

    private static string? NameOf(RouteEndpoint endpoint) => endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName;

    private static HostPlacement? PlacementOf(RouteEndpoint endpoint) => endpoint.Metadata.GetMetadata<HostPlacementMetadata>()?.Placement;

    [Fact]
    public async Task Every_endpoint_that_starts_a_session_answers_on_one_host_only()
    {
        var starts = (await EndpointsAsync())
            .Where(e => e.Metadata.GetMetadata<SignsInMetadata>() is not null || e.Metadata.GetMetadata<IgnoresSessionMetadata>() is not null).ToList();

        Assert.Equal(["account.create_session", "account.reset_password", "account.send_password_reset", "invitation.accept", "setup.claim"],
            starts.Where(e => PlacementOf(e) == HostPlacement.Console).Select(NameOf).Order(StringComparer.Ordinal));
        Assert.Equal(["cli_login.exchange", "cli_login.start"], starts.Where(e => PlacementOf(e) == HostPlacement.Api).Select(NameOf).Order(StringComparer.Ordinal));
        Assert.Equal(7, starts.Count);
    }

    [Fact]
    public async Task The_console_host_answers_the_management_surface_and_three_other_routes()
    {
        var endpoints = await EndpointsAsync();
        Assert.Equal(["/github/app/callback", "/oauth/authorize", "/setup/probe/{nonce}"],
            endpoints.Where(e => PlacementOf(e) == HostPlacement.Both).Select(PathOf).Order(StringComparer.Ordinal));

        foreach (var endpoint in endpoints.Where(e => ConsoleHostMiddleware.Allows(HostKind.Console, e) && PlacementOf(e) != HostPlacement.Both))
        {
            Assert.True(endpoint.Metadata.GetMetadata<SurfaceMetadata>()?.Surface == ApiSurface.Management, $"{PathOf(endpoint)} answers on the console host.");
        }

        // Everything else answers on the API host, as it did.
        Assert.Equal(5, endpoints.Count(e => !ConsoleHostMiddleware.Allows(HostKind.Api, e)));
        Assert.All(endpoints, e => Assert.True(ConsoleHostMiddleware.Allows(HostKind.Shared, e) && ConsoleHostMiddleware.Allows(HostKind.Local, e)));
    }
}
