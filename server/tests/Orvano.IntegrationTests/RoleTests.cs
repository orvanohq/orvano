using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Every management endpoint declares exactly one access mark, and the contract says so (spec 0011, AC-1, AC-18).</summary>
public sealed class RoleCoverageTests
{
    [Fact]
    public async Task Every_management_endpoint_of_the_real_host_carries_exactly_one_access_mark()
    {
        await using var host = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase);
        Assert.Empty(AccessCoverage.Check(host.Services.GetRequiredService<IEnumerable<EndpointDataSource>>()));
    }

    [Fact]
    public async Task The_committed_contract_carries_x_orvano_role_exactly_where_an_endpoint_requires_a_role()
    {
        await using var host = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase);
        var marked = host.Services.GetRequiredService<IEnumerable<EndpointDataSource>>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<IEndpointNameMetadata>() is not null)
            .ToDictionary(e => e.Metadata.GetMetadata<IEndpointNameMetadata>()!.EndpointName, e => e.Metadata.GetMetadata<RequiresRoleMetadata>()?.Role.ToName(), StringComparer.Ordinal);

        var document = JsonNode.Parse(File.ReadAllText(Path.Combine(ContractCases.RepoRoot, "contract", "openapi.json")))!.AsObject();
        var inContract = (document["paths"] as JsonObject ?? []).SelectMany(p => p.Value as JsonObject ?? [])
            .ToDictionary(o => o.Value!["operationId"]!.GetValue<string>(), o => o.Value!["x-orvano-role"]?.GetValue<string>(), StringComparer.Ordinal);

        Assert.NotEmpty(inContract.Values.OfType<string>());
        foreach (var (operation, role) in inContract)
        {
            Assert.True(marked.TryGetValue(operation, out var expected), $"{operation} is in the contract but not on the host.");
            Assert.True(expected == role, $"{operation}: the endpoint requires '{expected}', the contract says '{role}'.");
        }
    }

    [Fact]
    public async Task An_unmarked_a_doubly_marked_and_a_viewer_change_endpoint_are_each_reported()
    {
        await using var bad = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase, configureServices: s => s.AddV1Endpoints(v1 =>
        {
            var group = v1.MapGroup("/planted").WithSurface(ApiSurface.Management);
            group.MapGet("/none", () => "x").WithName("planted.none");
            group.MapGet("/two", () => "x").WithName("planted.two").AllowAnonymous().RequiresRole(ApiRole.Admin);
            group.MapPost("/viewer", () => "x").WithName("planted.viewer").RequiresRole(ApiRole.Viewer);
            group.MapGet("/fine", () => "x").WithName("planted.fine").RequiresRole(ApiRole.Viewer);
            v1.MapGet("/planted/client", () => "x").WithName("planted.client").WithSurface(ApiSurface.Client);
        }));

        var violations = AccessCoverage.Check(bad.Services.GetRequiredService<IEnumerable<EndpointDataSource>>());

        Assert.Equal(3, violations.Count);
        Assert.Contains(violations, v => v.StartsWith("GET /v1/planted/none carries no access mark", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("GET /v1/planted/two carries 2 access marks", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("POST /v1/planted/viewer lets a viewer make a change", StringComparison.Ordinal));
    }

    // covers: spec 0030, AC-8
    [Fact]
    public async Task A_guest_mark_off_a_client_endpoint_beside_anonymous_or_without_a_project_is_reported()
    {
        await using var bad = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase, configureServices: s => s.AddV1Endpoints(v1 =>
        {
            v1.MapGet("/planted/guest_server", () => "x").WithName("planted.guest_server").WithSurface(ApiSurface.Server)
                .AllowsGuests().RequiresProject().RequiresScope(ApiScopes.DatabaseRead);
            v1.MapGet("/planted/guest_anonymous", () => "x").WithName("planted.guest_anonymous").WithSurface(ApiSurface.Client)
                .AllowsGuests().AllowAnonymous().RequiresProject();
            v1.MapGet("/planted/guest_no_project", () => "x").WithName("planted.guest_no_project").WithSurface(ApiSurface.Client)
                .AllowsGuests().RequiresScope(ApiScopes.DatabaseRead);
            v1.MapGet("/planted/guest_fine", () => "x").WithName("planted.guest_fine").WithSurface(ApiSurface.Client)
                .AllowsGuests().RequiresProject().RequiresScope(ApiScopes.DatabaseRead);
        }));
        var sources = bad.Services.GetRequiredService<IEnumerable<EndpointDataSource>>();

        var violations = AccessCoverage.Check(sources);

        Assert.Equal(3, violations.Count);
        Assert.Contains(violations, v => v.StartsWith("GET /v1/planted/guest_server allows guests but is not a client endpoint", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("GET /v1/planted/guest_anonymous carries both .AllowsGuests() and .AllowAnonymous()", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("GET /v1/planted/guest_no_project allows guests but does not act in a project", StringComparison.Ordinal));
        Assert.DoesNotContain(ScopeCoverage.Check(sources), v => v.Contains("guest_fine", StringComparison.Ordinal));
    }
}

/// <summary>The role steps of the <c>Authorize</c> stage (spec 0011, AC-2).</summary>
public sealed class AuthorizeRoleTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("GET", "/v1/secured/management", "viewer", 200)]
    [InlineData("POST", "/v1/secured/management", "viewer", 403)]
    [InlineData("POST", "/v1/secured/management", "developer", 200)]
    [InlineData("GET", "/v1/secured/admin", "viewer", 403)]
    [InlineData("GET", "/v1/secured/admin", "developer", 403)]
    [InlineData("POST", "/v1/secured/admin", "developer", 403)]
    [InlineData("GET", "/v1/secured/admin", "admin", 200)]
    [InlineData("POST", "/v1/secured/admin", "admin", 200)]
    public async Task A_role_below_the_mark_gets_role_required_and_the_handler_does_not_run(string method, string path, string role, int status)
    {
        await using var host = await HostAsync();
        using var client = host.Client();

        using var response = await client.SendAsync(ApiTestHost.Request(new HttpMethod(method), path, actor: ApiTestHost.NewAccount(), role: role), Cancel);

        if (status == 200)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return;
        }

        var problem = await ApiTestHost.ProblemAsync(response, HttpStatusCode.Forbidden, "auth.role_required");
        var detail = problem.GetProperty("detail").GetString()!;
        Assert.Contains($"you are a {role}", detail, StringComparison.Ordinal);
        Assert.Contains(path.EndsWith("admin", StringComparison.Ordinal) ? "the admin role" : "the developer role", detail, StringComparison.Ordinal);
        Assert.Contains("Members page", problem.GetProperty("hint").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_caller_with_no_membership_and_an_unmarked_management_endpoint_both_get_forbidden()
    {
        await using var host = await HostAsync();
        using var client = host.Client();

        await ApiTestHost.ProblemAsync(
            await client.SendAsync(ApiTestHost.Request(HttpMethod.Get, "/v1/secured/management", actor: ApiTestHost.NewAccount(), role: "none"), Cancel),
            HttpStatusCode.Forbidden, "auth.forbidden");
        await ApiTestHost.ProblemAsync(
            await client.SendAsync(ApiTestHost.Request(HttpMethod.Get, "/v1/secured/unmarked", actor: ApiTestHost.NewAccount()), Cancel),
            HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Contains(host.Logs.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error && e.Message.Contains("/v1/secured/unmarked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_role_change_applies_to_the_very_next_request_of_the_same_session()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var host = await HostAsync(owner);
        var session = await host.ClaimAsAdminAsync(Cancel);
        using var client = host.Client();

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/secured/admin", session), Cancel)).StatusCode);

        await ExecuteAsync(owner, "UPDATE projects.members SET role = 'viewer'", Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/secured/admin", session), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/secured/management", session), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Post, "/v1/secured/management", session), Cancel), HttpStatusCode.Forbidden, "auth.role_required");

        await ExecuteAsync(owner, "DELETE FROM projects.members", Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/secured/management", session), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session), Cancel)).StatusCode);
    }

    private async Task<OrvanoAppFactory> HostAsync(string? owner = null) =>
        await PipelineTestHost.Create(owner ?? await postgres.CreateDatabaseAsync(), settings: Settings(), consumers: false, configure: AuthProbes.Register).StartAsync(Cancel);
}

/// <summary><c>GET /v1/members</c> (spec 0011, AC-8).</summary>
public sealed class MemberListTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Any_member_lists_every_member_oldest_first_with_who_they_are_and_when_they_were_last_active()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var host = await PipelineTestHost.Create(owner, settings: Settings(), consumers: false).StartAsync(Cancel);
        var session = await host.ClaimAsAdminAsync(Cancel);
        using var client = host.Client();

        // Two more members whose accounts are gone (only possible inside a removal): listed with nulls.
        foreach (var role in new[] { "developer", "viewer" })
        {
            await ExecuteAsync(owner, $"""
                INSERT INTO projects.members (id, organization_id, account_id, role, created_at, updated_at)
                SELECT gen_random_uuid(), id, gen_random_uuid(), '{role}', now() + interval '1 second', now() + interval '1 second' FROM projects.organizations
                """, Cancel);
            await Task.Delay(5, Cancel);
        }

        var first = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/members?limit=2", session), Cancel), HttpStatusCode.OK, Cancel);
        var admin = first.GetProperty("data")[0];
        Assert.Equal(session.AccountId, admin.GetProperty("account_id").GetString());
        Assert.Equal(Email, admin.GetProperty("email").GetString());
        Assert.Equal(Name, admin.GetProperty("name").GetString());
        Assert.Equal("admin", admin.GetProperty("role").GetString());
        Assert.StartsWith("mem_", admin.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.NotEqual(System.Text.Json.JsonValueKind.Null, admin.GetProperty("last_seen_at").ValueKind);
        Assert.Equal("developer", first.GetProperty("data")[1].GetProperty("role").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, first.GetProperty("data")[1].GetProperty("email").ValueKind);

        var cursor = first.GetProperty("next_cursor").GetString()!;
        var second = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, $"/v1/members?limit=2&cursor={cursor}", session), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("viewer", Assert.Single(second.GetProperty("data").EnumerateArray()).GetProperty("role").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, second.GetProperty("next_cursor").ValueKind);

        using var asViewer = ApiTestHost.Request(HttpMethod.Get, "/v1/members", actor: ApiTestHost.NewAccount(), role: "viewer");
        Assert.Equal(3, (await JsonAsync(await client.SendAsync(asViewer, Cancel), HttpStatusCode.OK, Cancel)).GetProperty("data").GetArrayLength());
    }
}

/// <summary>
/// Every management operation of the committed contract, called as an admin, a developer and a viewer (spec 0011,
/// AC-3). Only the access outcome is checked: <c>auth.role_required</c> or not.
/// </summary>
public sealed class RoleMatrixTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly string[] Ladder = ["viewer", "developer", "admin"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_role_reaches_exactly_what_the_ladder_allows_on_every_management_operation()
    {
        var document = JsonNode.Parse(File.ReadAllText(Path.Combine(ContractCases.RepoRoot, "contract", "openapi.json")))!.AsObject();
        var operations = (document["paths"] as JsonObject ?? [])
            .SelectMany(path => (path.Value as JsonObject ?? []).Select(op => (Path: path.Key, Method: op.Key.ToUpperInvariant(), Operation: op.Value!)))
            .Where(o => o.Operation["x-orvano-sdk"]?["surface"]?.GetValue<string>() == "management")
            .ToList();
        Assert.NotEmpty(operations);

        await using var host = await PipelineTestHost.Create(await postgres.CreateDatabaseAsync(), settings: Settings(), consumers: false).StartAsync(Cancel);
        using var client = host.Client();
        var failures = new List<string>();
        foreach (var (path, method, operation) in operations)
        {
            var required = operation["x-orvano-role"]?.GetValue<string>();
            var mutating = method is "POST" or "PATCH" or "DELETE";
            foreach (var role in Ladder)
            {
                var url = path.Replace("{member_id}", "mem_01jf8k2m4q0000000000000000", StringComparison.Ordinal)
                    .Replace("{invitation_id}", "inv_01jf8k2m4q0000000000000000", StringComparison.Ordinal)
                    .Replace("{project_id}", "prj_01jf8k2m4q0000000000000000", StringComparison.Ordinal)
                    .Replace("{platform_id}", "plt_01jf8k2m4q0000000000000000", StringComparison.Ordinal)
                    .Replace("{api_key_id}", "key_01jf8k2m4q0000000000000000", StringComparison.Ordinal)
                    .Replace("{signing_key_id}", "sgk_01jf8k2m4q0000000000000000", StringComparison.Ordinal)
                    .Replace("{audit_event_id}", "aud_01jf8k2m4q0000000000000000", StringComparison.Ordinal)
                    .Replace("{kind}", "verification", StringComparison.Ordinal);
                using var request = ApiTestHost.Request(new HttpMethod(method), url, json: mutating ? "{}" : null, actor: ApiTestHost.NewAccount(), role: role);
                using var response = await client.SendAsync(ContractCheck.Skip(request), Cancel);
                var body = await response.Content.ReadAsStringAsync(Cancel);
                var denied = response.StatusCode == HttpStatusCode.Forbidden && body.Contains("\"auth.role_required\"", StringComparison.Ordinal);
                var expected = required is not null
                    && (Array.IndexOf(Ladder, role) < Array.IndexOf(Ladder, required) || (role == "viewer" && mutating));
                if (denied != expected)
                {
                    failures.Add($"{method} {path} as {role}: expected {(expected ? "auth.role_required" : "no role denial")}, got {(int)response.StatusCode} {body}");
                }
            }
        }

        Assert.Empty(failures);
        Assert.Contains(operations, o => o.Operation["x-orvano-role"]?.GetValue<string>() == "admin" && o.Method == "DELETE");

        // Spec 0016, AC-20: the signing key reads are for viewers, the changes for developers.
        foreach (var (id, role) in new[] { ("signing_key.list", "viewer"), ("signing_key.get", "viewer"), ("signing_key.rotate", "developer"), ("signing_key.revoke", "developer") })
        {
            Assert.Contains(operations, o => o.Operation["operationId"]?.GetValue<string>() == id && o.Operation["x-orvano-role"]?.GetValue<string>() == role);
        }

        // Spec 0024, AC-16: the account email list is for admins; recovery and reset are anonymous, with no role.
        Assert.Contains(operations, o => o.Operation["operationId"]?.GetValue<string>() == "account_email.list" && o.Operation["x-orvano-role"]?.GetValue<string>() == "admin");
        foreach (var open in new[] { "account.send_password_reset", "account.reset_password" })
        {
            Assert.Contains(operations, o => o.Operation["operationId"]?.GetValue<string>() == open && o.Operation["x-orvano-role"] is null);
        }

        // Spec 0014, AC-7: both audit reads are in the matrix, for admins only.
        foreach (var audit in new[] { "audit_events.list", "audit_events.get" })
        {
            Assert.Contains(operations, o => o.Operation["operationId"]?.GetValue<string>() == audit && o.Operation["x-orvano-role"]?.GetValue<string>() == "admin");
        }
    }
}
