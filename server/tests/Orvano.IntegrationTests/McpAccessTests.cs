using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Who may reach <c>/mcp</c> (spec 0035, AC-1 to AC-3): the method, token, origin, size and switch checks of the gate.</summary>
public sealed class McpAccessTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-1, AC-2
    [Fact]
    public async Task Only_a_live_agent_token_gets_in_and_each_refusal_answers_its_problem_and_challenge()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, _, admin) = await StartAsync(postgres, Cancel, null, services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel);
        var (_, live) = await client.IssueAgentTokenAsync(admin, project, Cancel);
        var (revokedBody, revoked) = await client.IssueAgentTokenAsync(admin, project, Cancel, name: "Revoked");
        var (_, expiring) = await client.IssueAgentTokenAsync(admin, project, Cancel, name: "Short", expiresInSeconds: 300);
        await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/agent_tokens/{revokedBody.GetProperty("id").GetString()}", admin, project), Cancel);

        foreach (var (bearer, scheme) in new (string?, string)[] { (null, "Bearer"), (key, "Bearer"), ("orl_" + new string('a', 48), "Bearer"), ("eyJhbGciOiJFUzI1NiJ9.e30.x", "Bearer"), (live, "Basic") })
        {
            using var response = await client.SendAsync(McpRaw.Post(bearer, scheme: scheme), Cancel);
            await ApiTestHost.ProblemAsync(response, HttpStatusCode.Unauthorized, "mcp.agent_token_required");
            // Spec 0063, AC-3: with OAuth on (the default) the challenge names the resource document.
            Assert.Equal(Challenge(error: false), response.Headers.WwwAuthenticate.ToString());
        }

        clock.Advance(TimeSpan.FromMinutes(6));
        foreach (var (bearer, code) in new[] { (revoked, "agent_token.revoked"), (expiring, "agent_token.expired"), ("ora_" + new string('0', 48), "agent_token.invalid") })
        {
            using var response = await client.SendAsync(McpRaw.Post(bearer), Cancel);
            await ApiTestHost.ProblemAsync(response, HttpStatusCode.Unauthorized, code);
            Assert.Equal(Challenge(error: true), response.Headers.WwwAuthenticate.ToString());
        }

        using var ok = await client.SendAsync(McpRaw.Post(live), Cancel);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.False(ok.Headers.Contains("Mcp-Session-Id"));
        Assert.Contains("\"name\":\"orvano\"", await ok.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Delete })
        {
            using var request = new HttpRequestMessage(method, "/mcp");
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + live);
            request.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
            await ApiTestHost.ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.MethodNotAllowed, "route.method_not_allowed");
        }
    }

    // covers: AC-1, AC-3
    [Fact]
    public async Task The_origin_and_size_are_checked_before_the_token_and_the_switch_turns_the_route_off()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Ai:Mcp:AllowedOrigins:0"] = "http://localhost:6274",
            ["Ai:Mcp:MaxRequestBytes"] = "65536",
        });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel);

        foreach (var origin in new[] { "https://evil.example", "null", "http://localhost:6275" })
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(McpRaw.Post(null, origin: origin), Cancel), HttpStatusCode.Forbidden, "mcp.origin_forbidden");
        }

        foreach (var origin in new[] { "HTTP://LOCALHOST:6274", OrvanoAppFactory.TestPublicUrl })
        {
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(McpRaw.Post(token, origin: origin), Cancel)).StatusCode);
        }

        var big = McpRaw.Initialize.Replace("\"raw\"", "\"" + new string('a', 70_000) + "\"", StringComparison.Ordinal);
        await ApiTestHost.ProblemAsync(await client.SendAsync(McpRaw.Post(token, big), Cancel), HttpStatusCode.RequestEntityTooLarge, "request.too_large");
        using var chunked = McpRaw.Post(token);
        chunked.Content = new StreamContent(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(big)));
        chunked.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        chunked.Headers.TransferEncodingChunked = true;
        await ApiTestHost.ProblemAsync(await client.SendAsync(chunked, Cancel), HttpStatusCode.RequestEntityTooLarge, "request.too_large");

        var (off, _, _) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Ai:Mcp:Enabled"] = "false" });
        await using var _o = off;
        using var offClient = off.Client();
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Get, HttpMethod.Delete })
        {
            await ApiTestHost.ProblemAsync(await offClient.SendAsync(new HttpRequestMessage(method, "/mcp"), Cancel), HttpStatusCode.NotFound, "route.not_found");
        }
    }

    private static string Challenge(bool error) =>
        $"Bearer {(error ? "error=\"invalid_token\", " : "")}realm=\"orvano\", resource_metadata=\"{OrvanoAppFactory.TestPublicUrl}/.well-known/oauth-protected-resource/mcp\", scope=\"database.read database.write\"";
}
