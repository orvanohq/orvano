using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>CORS on <c>client</c> endpoints from the registered web platforms (spec 0012, AC-11, AC-12).</summary>
public sealed class CorsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Probe = "/v1/test/cors";
    private const string SecuredProbe = "/v1/test/cors_secured";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_registered_origin_gets_its_exact_origin_and_the_exposed_headers_and_never_a_wildcard_or_credentials()
    {
        var (host, admin, a, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await client.CreatePlatformAsync(admin, a, "web", "http://localhost", Cancel);

        using var response = await client.SendAsync(Real(HttpMethod.Get, Probe, "http://localhost:5173", a), Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("http://localhost:5173", Header(response, "Access-Control-Allow-Origin"));
        var exposed = Header(response, "Access-Control-Expose-Headers")!.Split(',').Select(h => h.Trim());
        Assert.Equal(ApiHeaders.ExposedResponseHeaders.Order(StringComparer.OrdinalIgnoreCase), exposed.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Origin", Header(response, "Vary"), StringComparison.Ordinal);
        Assert.Null(Header(response, "Access-Control-Allow-Credentials"));
    }

    [Fact]
    public async Task An_unknown_origin_gets_no_allow_header_but_the_handler_runs_and_vary_is_there()
    {
        var (host, admin, a, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await client.CreatePlatformAsync(admin, a, "web", "http://localhost:3000", Cancel);

        foreach (var origin in new[] { "https://evil.example.com", "http://localhost:5173", "null" })
        {
            using var response = await client.SendAsync(Real(HttpMethod.Post, Probe, origin, a), Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Null(Header(response, "Access-Control-Allow-Origin"));
            Assert.Null(Header(response, "Access-Control-Expose-Headers"));
            Assert.Contains("Origin", Header(response, "Vary"), StringComparison.Ordinal);
        }

        using var noOrigin = await client.SendAsync(ContractCheck.Skip(new HttpRequestMessage(HttpMethod.Get, Probe)), Cancel);
        Assert.Contains("Origin", Header(noOrigin, "Vary"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_preflight_passes_for_an_origin_of_any_project_but_the_real_request_is_judged_by_its_own_project()
    {
        var (host, admin, a, b) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await client.CreatePlatformAsync(admin, b, "web", "https://b.example.com", Cancel);

        using var preflight = await client.SendAsync(Preflight(Probe, "https://b.example.com"), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, preflight.StatusCode);
        Assert.Equal("https://b.example.com", Header(preflight, "Access-Control-Allow-Origin"));
        Assert.Equal("600", Header(preflight, "Access-Control-Max-Age"));
        var allowed = Header(preflight, "Access-Control-Allow-Headers")!.Split(',').Select(h => h.Trim().ToLowerInvariant()).ToList();
        Assert.Contains("traceparent", allowed);
        Assert.Contains("orvano-project", allowed);
        Assert.NotNull(Header(preflight, "Access-Control-Allow-Methods"));
        Assert.Null(Header(preflight, "Access-Control-Allow-Credentials"));

        using var real = await client.SendAsync(Real(HttpMethod.Post, Probe, "https://b.example.com", a), Cancel);
        Assert.Null(Header(real, "Access-Control-Allow-Origin"));

        using var unknown = await client.SendAsync(Preflight(Probe, "https://evil.example.com"), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, unknown.StatusCode);
        Assert.Null(Header(unknown, "Access-Control-Allow-Origin"));
        Assert.Null(Header(unknown, "Access-Control-Allow-Methods"));
        Assert.Null(Header(unknown, "Access-Control-Max-Age"));
    }

    [Fact]
    public async Task A_management_endpoint_never_gets_cors_headers()
    {
        var (host, admin, a, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await client.CreatePlatformAsync(admin, a, "web", "https://a.example.com", Cancel);

        using var preflight = await client.SendAsync(Preflight("/v1/projects", "https://a.example.com"), Cancel);
        Assert.Null(Header(preflight, "Access-Control-Allow-Origin"));
        Assert.Null(Header(preflight, "Access-Control-Allow-Methods"));

        using var request = Request(HttpMethod.Get, "/v1/platforms", admin);
        request.Headers.Add("Origin", "https://a.example.com");
        request.Headers.Add(ProjectHeader, a);
        using var real = await client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.OK, real.StatusCode);
        Assert.Null(Header(real, "Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Vary_origin_and_the_allow_header_are_on_a_401_too()
    {
        var (host, admin, a, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await client.CreatePlatformAsync(admin, a, "web", "https://a.example.com", Cancel);

        using var response = await client.SendAsync(Real(HttpMethod.Get, SecuredProbe, "https://a.example.com", a), Cancel);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("Origin", Header(response, "Vary"), StringComparison.Ordinal);
        Assert.Equal("https://a.example.com", Header(response, "Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task A_platform_change_is_seen_by_the_very_next_request()
    {
        var (host, admin, a, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();

        using (var before = await client.SendAsync(Real(HttpMethod.Get, Probe, "https://a.example.com", a), Cancel))
        {
            Assert.Null(Header(before, "Access-Control-Allow-Origin"));
        }

        var platform = (await client.CreatePlatformAsync(admin, a, "web", "https://a.example.com", Cancel)).GetProperty("id").GetString()!;
        using (var added = await client.SendAsync(Real(HttpMethod.Get, Probe, "https://a.example.com", a), Cancel))
        {
            Assert.Equal("https://a.example.com", Header(added, "Access-Control-Allow-Origin"));
        }

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/platforms/{platform}", admin, a, new { identifier = "https://b.example.com" }), Cancel), HttpStatusCode.OK, Cancel);
        using (var changed = await client.SendAsync(Real(HttpMethod.Get, Probe, "https://a.example.com", a), Cancel))
        {
            Assert.Null(Header(changed, "Access-Control-Allow-Origin"));
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/platforms/{platform}", admin, a), Cancel)).StatusCode);
        using (var removed = await client.SendAsync(Preflight(Probe, "https://b.example.com"), Cancel))
        {
            Assert.Null(Header(removed, "Access-Control-Allow-Origin"));
        }
    }

    [Fact]
    public async Task Deleting_a_project_removes_its_origins_at_once()
    {
        var (host, admin, a, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await client.CreatePlatformAsync(admin, a, "web", "https://a.example.com", Cancel);
        using (var known = await client.SendAsync(Preflight(Probe, "https://a.example.com"), Cancel))
        {
            Assert.NotNull(Header(known, "Access-Control-Allow-Origin"));
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{a}", admin), Cancel)).StatusCode);

        using var gone = await client.SendAsync(Preflight(Probe, "https://a.example.com"), Cancel);
        Assert.Null(Header(gone, "Access-Control-Allow-Origin"));
    }

    // Spec 0012, AC-19. The listener sees every host in the process, so the checks look for this test's own values.
    [Fact]
    public async Task The_projects_cors_and_signing_key_instruments_are_recorded()
    {
        var measured = new System.Collections.Concurrent.ConcurrentBag<(string Name, string Tags)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name is "Orvano.Projects" or "Orvano.Auth")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) => measured.Add((instrument.Name, Tags(tags))));
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => measured.Add((instrument.Name, Tags(tags))));
        listener.Start();

        var (host, admin, a, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);
        var c = await client.CreateProjectIdAsync(admin, "C", Cancel);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);
        for (var i = 0; i < 3; i++)
        {
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        using (await client.SendAsync(Real(HttpMethod.Get, Probe, "https://evil.example.com", a), Cancel))
        {
        }

        using (await client.SendAsync(Preflight(Probe, "https://evil.example.com"), Cancel))
        {
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{c}", admin), Cancel)).StatusCode);

        Assert.Contains(measured, m => m.Name == "orvano.projects.created");
        Assert.Contains(measured, m => m.Name == "orvano.projects.deleted");
        Assert.Contains(measured, m => m.Name == "orvano.projects.delete.duration" && m.Tags == "outcome=deleted");
        Assert.Contains(measured, m => m.Name == "orvano.cors.refused" && m.Tags == "preflight=false");
        Assert.Contains(measured, m => m.Name == "orvano.cors.refused" && m.Tags == "preflight=true");
        Assert.Contains(measured, m => m.Name == "orvano.auth.signing_keys.created");
    }

    private static string Tags(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var parts = new List<string>();
        foreach (var tag in tags)
        {
            parts.Add($"{tag.Key}={tag.Value}");
        }

        return string.Join(",", parts);
    }

    private async Task<(OrvanoAppFactory Host, TestSession Admin, string A, string B)> StartAsync()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, configure: services => services.AddV1Endpoints(MapProbes));
        using var client = host.Client();
        var a = await client.CreateProjectIdAsync(admin, "A", Cancel);
        var b = await client.CreateProjectIdAsync(admin, "B", Cancel);
        return (host, admin, a, b);
    }

    private static void MapProbes(RouteGroupBuilder v1)
    {
        var open = v1.MapGroup("/test/cors").WithSurface(ApiSurface.Client).AllowAnonymous().ExcludeFromDescription();
        open.MapGet("", () => TypedResults.Ok(new { ok = true }));
        open.MapPost("", () => TypedResults.Ok(new { ok = true }));
        var secured = v1.MapGroup("/test/cors_secured").WithSurface(ApiSurface.Client).ExcludeFromDescription();
        secured.MapGet("", () => TypedResults.Ok(new { ok = true }));
    }

    private static HttpRequestMessage Real(HttpMethod method, string path, string origin, string project)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Origin", origin);
        request.Headers.Add(ProjectHeader, project);
        return ContractCheck.Skip(request);
    }

    private static HttpRequestMessage Preflight(string path, string origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "content-type, orvano-project, traceparent");
        return ContractCheck.Skip(request);
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(", ", values)
        : response.Content.Headers.TryGetValues(name, out var content) ? string.Join(", ", content)
        : null;
}
