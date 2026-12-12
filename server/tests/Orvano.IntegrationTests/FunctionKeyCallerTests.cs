using System.Net;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.CallTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0062, the Beta properties around who calls: what a function key's change is recorded as, the guest rate limit
/// tier on <c>/fn</c>, and the call depth cap.
/// </summary>
public sealed class FunctionKeyCallerTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly string[] AnyCaller = ["any"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-7
    [Fact]
    public async Task A_change_made_with_a_function_key_is_recorded_as_the_function_in_its_event_and_audit_row()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Recorded", Cancel);
        var function = await client.DeployedAsync(host, admin, project, AnyCaller);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel)).StatusCode);
        var key = executor.LastHeaders()["Orvano-Key"];

        using var created = await client.SendAsync(WithKey(HttpMethod.Post, "/v1/users", key, project, new { email = "made-by-a-function@example.com" }), Cancel);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var functionId = FunctionId.Parse(function, null).Value;
        Assert.Equal(("function", functionId), await ActorOfAsync(owner, "core.audit_events", "user.created"));
        Assert.Equal(("function", functionId), await ActorOfAsync(owner, "core.outbox_events", "user.created"));
    }

    // covers: AC-4
    [Fact]
    public async Task Guests_on_fn_count_per_address_in_their_own_tier_before_the_project_is_read()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string> { ["Api:RateLimits:FunctionGuests"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Limited", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller);
        var (_, serverKey) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.FunctionsWrite]);
        const string Peer = "203.0.113.61";

        for (var i = 0; i < 2; i++)
        {
            using var ok = await client.SendAsync(FromPeer(Call(HttpMethod.Get, project, "hello"), Peer), Cancel);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal("2", ok.Headers.GetValues("RateLimit-Limit").Single());
        }

        await ProblemAsync(await client.SendAsync(FromPeer(Call(HttpMethod.Get, project, "hello"), Peer), Cancel), HttpStatusCode.TooManyRequests, "rate_limit.exceeded");
        await ProblemAsync(await client.SendAsync(FromPeer(Call(HttpMethod.Get, ProjectId.New().ToString(), "hello"), Peer), Cancel),
            HttpStatusCode.TooManyRequests, "rate_limit.exceeded");
        Assert.Equal(2, executor.Invocations.Count);

        // Another address has its own guest budget, and a key from the same address counts in the server tier.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(FromPeer(Call(HttpMethod.Get, project, "hello"), "203.0.113.62"), Cancel)).StatusCode);
        using var keyed = await client.SendAsync(FromPeer(Call(HttpMethod.Get, project, "hello", serverKey), Peer), Cancel);
        Assert.Equal(HttpStatusCode.OK, keyed.StatusCode);
        Assert.NotEqual("2", keyed.Headers.GetValues("RateLimit-Limit").Single());
    }

    // covers: AC-8
    [Fact]
    public async Task A_call_deeper_than_max_depth_is_refused_before_anything_runs()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string> { ["Functions:Calls:MaxDepth"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Deep", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel)).StatusCode);
        var first = executor.LastHeaders()["Orvano-Key"];
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Call(HttpMethod.Get, project, "hello", first), Cancel)).StatusCode);
        var second = executor.LastHeaders()["Orvano-Key"];

        await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, project, "hello", second), Cancel), HttpStatusCode.Conflict, "function_call.depth_exceeded");
        await ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Post, "/v1/functions/hello/invoke", second, project, new { }), Cancel),
            HttpStatusCode.Conflict, "function_call.depth_exceeded");

        Assert.Equal(2, executor.Invocations.Count);
        Assert.Equal(["ok http function 2", "ok http guest 1"], await RunsAsync(owner, project));
    }

    private static HttpRequestMessage FromPeer(HttpRequestMessage request, string peer)
    {
        request.Headers.Add(PeerHeader, peer);
        return request;
    }

    private static async Task<(string Type, Guid Id)> ActorOfAsync(string owner, string table, string action)
    {
        var column = table == "core.audit_events" ? "action" : "type";
        var type = await ScalarAsync<string>(owner, $"SELECT actor_type FROM {table} WHERE {column} = $1 ORDER BY occurred_at DESC LIMIT 1", Cancel, action);
        var id = await ScalarAsync<Guid>(owner, $"SELECT actor_id FROM {table} WHERE {column} = $1 ORDER BY occurred_at DESC LIMIT 1", Cancel, action);
        return (type!, id);
    }
}
