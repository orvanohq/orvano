using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0063 discovery: the two metadata documents, CORS, the <c>/mcp</c> challenge and the switch (AC-1 to AC-3), and the route pin.</summary>
public sealed class AgentOAuthDiscoveryTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Origin = OrvanoAppFactory.TestPublicUrl;
    private const string Challenge = $"Bearer realm=\"orvano\", resource_metadata=\"{Origin}/.well-known/oauth-protected-resource/mcp\", scope=\"database.read database.write\"";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-1, AC-2
    [Fact]
    public async Task Both_metadata_documents_describe_this_server_from_its_public_url()
    {
        var (host, _, _) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        foreach (var path in (string[])["/.well-known/oauth-protected-resource/mcp", "/.well-known/oauth-protected-resource"])
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Host = "attacker.example";
            using var response = await client.SendAsync(request, Cancel);
            var body = await JsonAsync(response, HttpStatusCode.OK, Cancel);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("public, max-age=300", response.Headers.CacheControl?.ToString());
            Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
            Assert.Equal(Origin + "/mcp", body.GetProperty("resource").GetString());
            Assert.Equal([Origin], body.GetProperty("authorization_servers").EnumerateArray().Select(s => s.GetString()));
            Assert.Equal(AgentScopes.All, body.GetProperty("scopes_supported").EnumerateArray().Select(s => s.GetString()!));
            Assert.Equal(["header"], body.GetProperty("bearer_methods_supported").EnumerateArray().Select(s => s.GetString()));
            Assert.Equal("Orvano", body.GetProperty("resource_name").GetString());
            Assert.Equal(Origin + "/docs/start/mcp-oauth/", body.GetProperty("resource_documentation").GetString());
        }

        using (var response = await client.GetAsync("/.well-known/oauth-authorization-server", Cancel))
        {
            var body = await JsonAsync(response, HttpStatusCode.OK, Cancel);
            Assert.Equal(Origin, body.GetProperty("issuer").GetString());
            Assert.Equal(Origin + "/oauth/authorize", body.GetProperty("authorization_endpoint").GetString());
            Assert.Equal(Origin + "/oauth/token", body.GetProperty("token_endpoint").GetString());
            Assert.Equal(Origin + "/oauth/register", body.GetProperty("registration_endpoint").GetString());
            Assert.Equal(AgentScopes.All, body.GetProperty("scopes_supported").EnumerateArray().Select(s => s.GetString()!));
            Assert.Equal(["code"], Strings(body, "response_types_supported"));
            Assert.Equal(["query"], Strings(body, "response_modes_supported"));
            Assert.Equal(["authorization_code"], Strings(body, "grant_types_supported"));
            Assert.Equal(["none"], Strings(body, "token_endpoint_auth_methods_supported"));
            Assert.Equal(["S256"], Strings(body, "code_challenge_methods_supported"));
            Assert.True(body.GetProperty("client_id_metadata_document_supported").GetBoolean());
            Assert.True(body.GetProperty("authorization_response_iss_parameter_supported").GetBoolean());
            Assert.Equal(Origin + "/docs/start/mcp-oauth/", body.GetProperty("service_documentation").GetString());
        }

        foreach (var path in (string[])["/.well-known/openid-configuration", "/.well-known/openid-configuration/mcp", "/.well-known/oauth-authorization-server/mcp", "/.well-known/oauth-protected-resource/v1"])
        {
            using var response = await client.GetAsync(path, Cancel);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    // covers: AC-2
    [Fact]
    public async Task Cors_is_open_without_credentials_except_on_authorize()
    {
        var (host, _, _) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        foreach (var path in (string[])["/.well-known/oauth-protected-resource/mcp", "/.well-known/oauth-protected-resource", "/.well-known/oauth-authorization-server", "/oauth/register", "/oauth/token"])
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, path);
            request.Headers.Add("Origin", "https://inspector.example");
            request.Headers.Add("Access-Control-Request-Method", "POST");
            using var response = await client.SendAsync(request, Cancel);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
            Assert.Equal("GET, POST, OPTIONS", response.Headers.GetValues("Access-Control-Allow-Methods").Single());
            Assert.Equal("Content-Type, Authorization, MCP-Protocol-Version", response.Headers.GetValues("Access-Control-Allow-Headers").Single());
            Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
        }

        using var authorize = await client.GetAsync("/oauth/authorize", Cancel);
        Assert.False(authorize.Headers.Contains("Access-Control-Allow-Origin"));
    }

    // covers: AC-3
    [Fact]
    public async Task The_mcp_challenge_points_at_the_resource_metadata()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        using (var missing = await client.SendAsync(McpRaw.Post(null), Cancel))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
            Assert.Equal(Challenge, Assert.Single(missing.Headers.GetValues("WWW-Authenticate")));
        }

        var (body, token) = await client.IssueAgentTokenAsync(admin, project, Cancel);
        using (var revoke = await client.SendAsync(AgentOAuthTestSupport.Consent(HttpMethod.Delete, $"/v1/agent_tokens/{body.GetProperty("id").GetString()}", admin, null, project), Cancel))
        {
            Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        }

        using (var revoked = await client.SendAsync(McpRaw.Post(token), Cancel))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
            Assert.Equal("Bearer error=\"invalid_token\", " + Challenge["Bearer ".Length..], Assert.Single(revoked.Headers.GetValues("WWW-Authenticate")));
            Assert.Equal("agent_token.revoked", (await JsonAsync(revoked, HttpStatusCode.Unauthorized, Cancel)).GetProperty("code").GetString());
        }

        using (var origin = await client.SendAsync(McpRaw.Post(token, origin: "https://evil.example"), Cancel))
        {
            Assert.Equal(HttpStatusCode.Forbidden, origin.StatusCode);
            Assert.False(origin.Headers.Contains("WWW-Authenticate"));
        }
    }

    // covers: AC-2, AC-3
    [Fact]
    public async Task Turned_off_every_route_answers_404_and_the_challenge_is_spec_0035s()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Ai:OAuth:Enabled"] = "false" });
        await using var _h = host;
        using var client = host.Client();

        foreach (var (method, path) in ((HttpMethod, string)[])[(HttpMethod.Get, "/.well-known/oauth-protected-resource/mcp"), (HttpMethod.Get, "/.well-known/oauth-protected-resource"),
            (HttpMethod.Get, "/.well-known/oauth-authorization-server"), (HttpMethod.Post, "/oauth/register"), (HttpMethod.Get, "/oauth/authorize"), (HttpMethod.Post, "/oauth/token"),
            (HttpMethod.Options, "/oauth/token")])
        {
            using var response = await client.SendAsync(new HttpRequestMessage(method, path), Cancel);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using (var get = await client.SendAsync(Request(HttpMethod.Get, "/v1/agent_authorization", admin), Cancel))
        {
            Assert.Equal("route.not_found", (await JsonAsync(get, HttpStatusCode.NotFound, Cancel)).GetProperty("code").GetString());
        }

        using var missing = await client.SendAsync(McpRaw.Post(null), Cancel);
        Assert.Equal("Bearer realm=\"orvano\"", Assert.Single(missing.Headers.GetValues("WWW-Authenticate")));
    }

    // covers: AC-25
    [Fact]
    public async Task The_oauth_routes_are_the_only_new_routes_outside_v1_and_stay_out_of_the_contract()
    {
        var (host, _, _) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        var outside = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText is { } raw && !raw.StartsWith("/v1", StringComparison.Ordinal))
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"]).Select(m => $"{m} {e.RoutePattern.RawText}"))
            .Where(r => r.Contains("oauth", StringComparison.Ordinal) && !r.Contains("/auth/oauth/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);
        Assert.Equal([
            "GET /.well-known/oauth-authorization-server",
            "GET /.well-known/oauth-protected-resource",
            "GET /.well-known/oauth-protected-resource/mcp",
            "GET /oauth/authorize",
            "OPTIONS /.well-known/oauth-authorization-server",
            "OPTIONS /.well-known/oauth-protected-resource",
            "OPTIONS /.well-known/oauth-protected-resource/mcp",
            "OPTIONS /oauth/register",
            "OPTIONS /oauth/token",
            "POST /oauth/register",
            "POST /oauth/token",
        ], outside);

        var contract = await (await client.GetAsync(new Uri("/v1/contract/openapi", UriKind.Relative), Cancel)).Content.ReadAsStringAsync(Cancel);
        using var document = JsonDocument.Parse(contract);
        var paths = document.RootElement.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToList();
        Assert.DoesNotContain(paths, p => p.StartsWith("/oauth", StringComparison.Ordinal) || p.StartsWith("/.well-known", StringComparison.Ordinal));
        Assert.Contains("/v1/agent_authorization/approve", paths);
    }

    private static IEnumerable<string?> Strings(JsonElement body, string name) => body.GetProperty(name).EnumerateArray().Select(s => s.GetString());
}
