using System.Net;
using System.Text;
using System.Text.Json;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CallTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.TriggerTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0064: an event trigger fires one call through the consumer, the firing job and spec 0062's call path.</summary>
public sealed class FunctionTriggerFiringTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly string[] Closed = [];
    private static readonly string[] UserCreated = ["user.created"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-7, AC-8, AC-10, AC-14
    [Fact]
    public async Task An_event_trigger_calls_the_function_once_with_the_event_body_and_records_the_run()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Tracer", Cancel);

        // A closed invoke rule: a trigger is a member's standing decision and passes no rule.
        await client.DeployedAsync(host, admin, project, Closed);
        await host.ArmTriggersAsync();
        var trigger = await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated });
        var triggerId = trigger.GetProperty("id").GetString()!;
        Assert.StartsWith("trg_", triggerId, StringComparison.Ordinal);
        Assert.Equal("event", trigger.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, trigger.GetProperty("next_run_at").ValueKind);
        Assert.Equal(JsonValueKind.Null, trigger.GetProperty("last_run").ValueKind);

        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.AuthWrite]);
        using var created = await client.SendAsync(WithKey(HttpMethod.Post, "/v1/users", key, project, new { email = "triggered@example.com" }), Cancel);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await host.FireTriggersAsync();

        var invocation = Assert.Single(executor.Invocations);
        var headers = invocation.Request.Headers!;
        Assert.Equal("POST", invocation.Request.Method);
        Assert.Equal("/", invocation.Request.Path);
        Assert.Equal("event", headers["Orvano-Trigger"]);
        Assert.Equal(triggerId, headers["Orvano-Trigger-Id"]);
        Assert.Equal("user.created", headers["Orvano-Event-Type"]);
        Assert.StartsWith("evt_", headers["Orvano-Event-Id"], StringComparison.Ordinal);
        Assert.Equal("system", headers["Orvano-Caller"]);
        Assert.False(headers.ContainsKey("Orvano-Caller-Id"));
        Assert.False(headers.ContainsKey("Orvano-User-Id"));
        Assert.False(headers.ContainsKey("Orvano-Client-Ip"));
        Assert.StartsWith("orf_", headers["Orvano-Key"], StringComparison.Ordinal);
        using var body = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(invocation.Request.BodyBase64!)));
        Assert.Equal("user.created", body.RootElement.GetProperty("type").GetString());
        Assert.Equal(headers["Orvano-Event-Id"], body.RootElement.GetProperty("id").GetString());

        Assert.Equal([$"ok event system 1 {triggerId}"], await TriggeredRunsAsync(owner, project));
        Assert.Equal(0, await FiringsAsync(owner, project));

        // A second pass of the same events adds nothing.
        await host.FireTriggersAsync();
        Assert.Single(executor.Invocations);

        var listed = await JsonAsync(await client.SendAsync(Triggers(HttpMethod.Get, admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var lastRun = Assert.Single(listed.GetProperty("data").EnumerateArray().ToList()).GetProperty("last_run");
        Assert.Equal("ok", lastRun.GetProperty("outcome").GetString());
    }
}
