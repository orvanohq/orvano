using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// The agent rules spec 0097 adds to <see cref="AgentCoverage"/> and the <c>Authorize</c> stage: a secret shown once is
/// never answered to an agent (SR-01), a change an agent may make always takes a write scope (SR-11), and a <c>/v1</c>
/// route with no surface tag refuses an agent as it refuses every other credential (SR-10).
/// </summary>
public sealed class AgentMarkRuleTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_secret_an_agent_can_reach_a_scopeless_agent_change_and_a_refusal_off_client_and_server_are_reported()
    {
        await using var bad = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase, configureServices: s => s.AddV1Endpoints(v1 =>
        {
            var group = v1.MapGroup("/planted");
            group.MapPost("/server_secret", () => "x").WithSurface(ApiSurface.Server).RequiresScope(ApiScopes.AuthWrite).RequiresProject().WithSecretResponse();
            group.MapPost("/server_refused", () => "x").WithSurface(ApiSurface.Server).RequiresScope(ApiScopes.AuthWrite).RequiresProject().WithSecretResponse().RefusesAgents();
            group.MapPost("/server_withheld", () => "x").WithSurface(ApiSurface.Server).RequiresScope(ApiScopes.AuthWrite).RequiresProject().WithSecretResponse().WithholdsSecretFromAgents();
            group.MapPost("/open_secret", () => "x").WithSurface(ApiSurface.Client).AllowAnonymous().WithSecretResponse();
            group.MapPost("/managed_secret", () => "x").WithSurface(ApiSurface.Management).RequiresRole(ApiRole.Developer).RequiresProject().AllowsAgents(ApiScopes.AuthWrite).WithSecretResponse();
            group.MapPost("/people_secret", () => "x").WithSurface(ApiSurface.Management).RequiresRole(ApiRole.Developer).RequiresProject().WithSecretResponse();
            group.MapPost("/scopeless", () => "x").WithSurface(ApiSurface.Management).RequiresRole(ApiRole.Developer).RequiresProject().AllowsAgents();
            group.MapGet("/scopeless_read", () => "x").WithSurface(ApiSurface.Management).RequiresRole(ApiRole.Viewer).RequiresProject().AllowsAgents();
            group.MapGet("/managed_refused", () => "x").WithSurface(ApiSurface.Management).RequiresRole(ApiRole.Viewer).RefusesAgents();
        }));

        var violations = AgentCoverage.Check(bad.Services.GetRequiredService<IEnumerable<EndpointDataSource>>());

        Assert.Contains(violations, v => v.StartsWith("POST /v1/planted/server_secret answers a secret shown once and an agent can call it", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("POST /v1/planted/managed_secret answers a secret shown once and an agent can call it", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("POST /v1/planted/scopeless makes a change and allows agents with no scope", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("GET /v1/planted/managed_refused refuses agents but is not a client or server endpoint", StringComparison.Ordinal));
        foreach (var fine in new[] { "server_refused", "server_withheld", "open_secret", "people_secret", "scopeless_read" })
        {
            Assert.DoesNotContain(violations, v => v.Contains($"/v1/planted/{fine} ", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task An_agent_is_refused_by_a_v1_route_with_no_surface_tag()
    {
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);

        await ApiTestHost.ProblemAsync(
            await client.SendAsync(ContractCheck.Skip(AsAgent(HttpMethod.Get, "/v1/test/keys/untagged", agent, project)), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        using var tagged = await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/test/keys/any", agent, project), Cancel);
        Assert.Equal(HttpStatusCode.OK, tagged.StatusCode);
    }
}
