using System.Net;
using System.Text.Json;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0050, AC-1 and AC-2: <c>realtime_stats.get</c> over real sockets.</summary>
public sealed class RealtimeStatsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Path = "/v1/realtime/stats";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-1
    [Fact]
    public async Task Ready_connections_are_counted_by_caller_kind_with_their_subscriptions_and_presence()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        var (_, realtimeKey) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead]);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.RealtimeRead]);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var zero = await StatsAsync(client, admin, project);
        Assert.Equal(0, zero.GetProperty("connections").GetInt32());
        Assert.Equal("process", zero.GetProperty("scope").GetString());

        var (guest, _) = await host.SignedInAsync(project, null);
        var (asUser, _) = await host.SignedInAsync(project, user.AccessToken);
        var (asKey, _) = await host.SignedInAsync(project, realtimeKey);
        var (asAgent, _) = await host.SignedInAsync(project, agent);
        var pending = await host.ConnectAsync(project); // never signs in: not counted
        await using (guest)
        await using (asKey)
        await using (asAgent)
        await using (pending)
        {
            await using (asUser)
            {
                await asUser.SubscribeAsync("bc", "broadcast.doc.1");
                await asUser.SubscribeAsync("pr", "presence.doc.1");
                await asUser.ExpectPresenceAsync("sync", "pr");
                await asUser.SendAsync(new { type = "presence", id = "pr", state = new { name = "A" } });
                await asUser.ExpectPresenceAsync("join", "pr");

                var stats = await StatsAsync(client, admin, project);
                Assert.Equal(4, stats.GetProperty("connections").GetInt32());
                var callers = stats.GetProperty("callers");
                Assert.Equal(1, callers.GetProperty("users").GetInt32());
                Assert.Equal(1, callers.GetProperty("guests").GetInt32());
                Assert.Equal(1, callers.GetProperty("api_keys").GetInt32());
                Assert.Equal(1, callers.GetProperty("agents").GetInt32());
                Assert.Equal(2, stats.GetProperty("subscriptions").GetInt32());
                Assert.Equal(1, stats.GetProperty("presence_members").GetInt32());
                Assert.True(DateTimeOffset.UtcNow - stats.GetProperty("measured_at").GetDateTimeOffset() < TimeSpan.FromMinutes(1));

                // Another project's count is its own: all zeros.
                var elsewhere = await StatsAsync(client, admin, other);
                Assert.Equal(0, elsewhere.GetProperty("connections").GetInt32());
                Assert.Equal(0, elsewhere.GetProperty("presence_members").GetInt32());
            }

            await host.WaitForConnectionsAsync(4);
            var after = await StatsAsync(client, admin, project);
            Assert.Equal(3, after.GetProperty("connections").GetInt32());
            Assert.Equal(0, after.GetProperty("callers").GetProperty("users").GetInt32());
            Assert.Equal(0, after.GetProperty("subscriptions").GetInt32());
            Assert.Equal(0, after.GetProperty("presence_members").GetInt32());
        }
    }

    // covers: AC-2
    [Fact]
    public async Task Viewers_and_agents_with_realtime_read_may_count_and_others_may_not()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RoomProjectAsync(admin);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel, email: "viewer@example.com");

        await StatsAsync(client, viewer, project);

        var (_, reader) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.RealtimeRead]);
        var byAgent = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, Path, reader, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0, byAgent.GetProperty("connections").GetInt32());
        var (_, noScope) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.DatabaseRead]);
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, Path, noScope, project), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");

        await using (var mcp = await host.McpAsync(reader, Cancel))
        {
            Assert.Contains(await mcp.ListToolsAsync(cancellationToken: Cancel), t => t.Name == "get_realtime_stats");
            Assert.DoesNotContain(await mcp.ListToolsAsync(cancellationToken: Cancel), t => t.Name.Contains("inspector", StringComparison.Ordinal));
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, Path, key, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        var anonymous = new HttpRequestMessage(HttpMethod.Get, Path);
        anonymous.Headers.Add("Orvano-Project", project);
        await ApiTestHost.ProblemAsync(await client.SendAsync(anonymous, Cancel), HttpStatusCode.Unauthorized, "auth.required");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, Path, admin), Cancel), HttpStatusCode.BadRequest, "project.required");
    }

    private static async Task<JsonElement> StatsAsync(HttpClient client, TestSession session, string project)
    {
        using var response = await client.SendAsync(InProject(HttpMethod.Get, Path, session, project), Cancel);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return await JsonAsync(response, HttpStatusCode.OK, Cancel);
    }
}
