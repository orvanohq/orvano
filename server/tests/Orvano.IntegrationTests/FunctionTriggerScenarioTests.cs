using System.Net;
using System.Text;
using System.Text.Json;
using Orvano.Infrastructure.Executor;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Sandbox;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CallTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.TriggerTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0064, the Beta properties of firing: arming, self events, chains, the backlog, retries, refusals and cron.</summary>
public sealed class FunctionTriggerScenarioTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly string[] AnyCaller = ["any"];
    private static readonly string[] UserCreated = ["user.created"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Func<SandboxInvocationRequest, Task<SandboxInvocationResult>> Busy() => _ =>
        throw new ExecutorProblemException(new Problem("https://orvano.dev/errors/sandbox.busy", "Executor busy", 503, "sandbox.busy", "busy", "", "",
            Orvano.Wire.Ids.RequestId.New(), null));

    private static async Task<string> NewUserAsync(HttpClient client, string bearer, string project, string email)
    {
        using var created = await client.SendAsync(WithKey(HttpMethod.Post, "/v1/users", bearer, project, new { email }), Cancel);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return email;
    }

    // covers: AC-7
    [Fact]
    public async Task Events_before_the_trigger_and_events_of_other_projects_never_fire_it()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Armed", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller);
        await host.ArmTriggersAsync();
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.AuthWrite]);
        var (_, otherKey) = await client.CreateKeyAsync(admin, other, Cancel, [ApiScopes.AuthWrite]);

        // Written and relayed before the trigger existed: its armed_at is later than the event.
        await NewUserAsync(client, key, project, "early@example.com");
        await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated });
        await NewUserAsync(client, otherKey, other, "elsewhere@example.com");
        await host.FireTriggersAsync();
        Assert.Empty(executor.Invocations);

        await NewUserAsync(client, key, project, "late@example.com");
        await host.FireTriggersAsync();
        Assert.Single(executor.Invocations);
        Assert.Single(await TriggeredRunsAsync(owner, project));
    }

    // covers: AC-7, AC-10, AC-11
    [Fact]
    public async Task A_chain_of_functions_stops_at_the_depth_cap_and_a_function_never_fires_itself()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string> { ["Functions:Calls:MaxDepth"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Chain", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller, "a");
        await client.DeployedAsync(host, admin, project, AnyCaller, "b");
        await host.ArmTriggersAsync();
        await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated }, "a");
        await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated }, "b");

        // A guest calls a (depth 1); a's key writes a user: only b fires, one deeper, with a's run as parent.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Call(HttpMethod.Get, project, "a"), Cancel)).StatusCode);
        var aRun = executor.LastHeaders()["Orvano-Run"];
        await NewUserAsync(client, executor.LastHeaders()["Orvano-Key"], project, "from-a@example.com");
        await host.FireTriggersAsync();
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.events WHERE type = 'user.created' AND call_depth = 1 AND actor_type = 'function'", Cancel));
        Assert.Equal(2, executor.Invocations.Count);
        var bHeaders = executor.LastHeaders();
        Assert.Equal("event", bHeaders["Orvano-Trigger"]);
        Assert.Equal(["ok event system 2"], (await TriggeredRunsAsync(owner, project)).Select(r => r[..r.LastIndexOf(' ')]));
        Assert.Equal(aRun, await ScalarAsync<string>(owner,
            "SELECT core.typeid('run', parent_run_id) FROM functions.runs WHERE project_id = $1 AND trigger_id IS NOT NULL", Cancel,
            Orvano.Wire.Ids.ProjectId.Parse(project, null).Value));

        // b's key (depth 2) writes a user: a would be depth 3, past the cap; b never fires itself.
        await NewUserAsync(client, bHeaders["Orvano-Key"], project, "from-b@example.com");
        await host.FireTriggersAsync();
        Assert.Equal(2, executor.Invocations.Count);
        Assert.Equal(["depth_exceeded event system 3", "ok event system 2"], (await TriggeredRunsAsync(owner, project)).Select(r => r[..r.LastIndexOf(' ')]));
        Assert.Equal(0, await FiringsAsync(owner, project));
        Assert.Null(await ScalarAsync<Guid?>(owner, "SELECT deployment_id FROM functions.runs WHERE outcome = 'depth_exceeded'", Cancel));
    }

    // covers: AC-10 (and spec 0065, AC-2)
    [Fact]
    public async Task A_refused_firing_reaches_the_log_once_even_when_its_batch_rolls_back_first()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string> { ["Functions:Calls:MaxDepth"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Once", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller, "a");
        await client.DeployedAsync(host, admin, project, AnyCaller, "b");
        await host.ArmTriggersAsync();
        await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated }, "b");
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.AuthWrite]);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Call(HttpMethod.Get, project, "a"), Cancel)).StatusCode);

        // One batch: an event past the depth cap, then one whose firing the database refuses for a moment.
        await NewUserAsync(client, executor.LastHeaders()["Orvano-Key"], project, "deep@example.com");
        await NewUserAsync(client, key, project, "plain@example.com");
        await host.Relay().RelayOnceAsync(Cancel);
        await ExecuteAsync(superuser, """
            CREATE FUNCTION public.refuse_firing() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'later' USING ERRCODE = '40001'; END $$;
            CREATE TRIGGER refuse_firing BEFORE INSERT ON functions.trigger_firings FOR EACH ROW EXECUTE FUNCTION public.refuse_firing();
            """, Cancel);
        Assert.Equal(Orvano.Infrastructure.Events.ConsumerRound.DatabaseFailure, await host.Consumers().RunConsumerOnceAsync("function_triggers", Cancel));
        await ExecuteAsync(superuser, "DROP FUNCTION public.refuse_firing() CASCADE", Cancel);
        Assert.Equal(Orvano.Infrastructure.Events.ConsumerRound.Handled, await host.Consumers().RunConsumerOnceAsync("function_triggers", Cancel));
        await host.FlushLogsAsync();

        Assert.Equal(1L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM functions.runs WHERE outcome = 'depth_exceeded'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM logs.entries WHERE message LIKE '%depth_exceeded%'", Cancel));
    }

    // covers: AC-12
    [Fact]
    public async Task Firings_past_the_backlog_cap_are_dropped_and_counted_on_the_trigger()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string>
        {
            ["Functions:Triggers:MaxPendingPerTrigger"] = "2",
            ["Functions:Triggers:MaxPendingPerProject"] = "2",
        });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Backlog", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller);
        await host.ArmTriggersAsync();
        var trigger = (await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated })).GetProperty("id").GetString()!;
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.AuthWrite]);
        for (var i = 0; i < 5; i++)
        {
            await NewUserAsync(client, key, project, $"many{i}@example.com");
        }

        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("function_triggers", Cancel);

        Assert.Equal(2, await FiringsAsync(owner, project));
        var got = await JsonAsync(await client.SendAsync(Triggers(HttpMethod.Get, admin, project, $"/{trigger}"), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(3, got.GetProperty("dropped_firings").GetInt64());
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(2, executor.Invocations.Count);
        Assert.Equal(0, await FiringsAsync(owner, project));
    }

    // covers: AC-14, AC-15
    [Fact]
    public async Task A_busy_executor_is_tried_again_with_the_same_event_and_a_new_run_until_the_last_try()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string> { ["Functions:Triggers:MaxAttempts"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Retry", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller);
        await host.ArmTriggersAsync();
        await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated });
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.AuthWrite]);
        executor.InvokeBehavior = Busy();

        await NewUserAsync(client, key, project, "busy@example.com");
        await host.FireTriggersAsync();
        Assert.Equal(1, await FiringsAsync(owner, project));
        Assert.Equal(5.0, await ScalarAsync<double>(owner,
            "SELECT round(extract(epoch FROM run_at - now()))::float8 FROM core.jobs WHERE kind = 'functions.fire_event'", Cancel), 1.0);

        await ExecuteAsync(owner, "UPDATE core.jobs SET run_at = now() WHERE kind = 'functions.fire_event'", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0, await FiringsAsync(owner, project));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'functions.fire_event' AND state IN ('queued', 'running')", Cancel));
        var runs = await TriggeredRunsAsync(owner, project);
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.StartsWith("busy event system 1", r, StringComparison.Ordinal));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(DISTINCT request_id) FROM functions.runs WHERE trigger_id IS NOT NULL", Cancel));

        // The function's own failure is never tried again.
        executor.InvokeBehavior = Echo(500);
        await NewUserAsync(client, key, project, "fails@example.com");
        await host.FireTriggersAsync();
        Assert.Equal(0, await FiringsAsync(owner, project));
        Assert.Equal(3, (await TriggeredRunsAsync(owner, project)).Count);
    }

    // covers: AC-13, AC-14
    [Fact]
    public async Task A_trigger_with_nothing_deployed_records_not_deployed_and_a_disabled_one_records_nothing()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Refusals", Cancel);
        await client.CreateFunctionAsync(admin, project);
        await host.ArmTriggersAsync();
        var trigger = (await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated })).GetProperty("id").GetString()!;
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.AuthWrite]);

        await NewUserAsync(client, key, project, "nobody-home@example.com");
        await host.FireTriggersAsync();
        Assert.Empty(executor.Invocations);
        Assert.Equal([$"not_deployed event system 1 {trigger}"], await TriggeredRunsAsync(owner, project));

        // Queued, then turned off before its job runs: the job deletes the firing and records no run.
        await NewUserAsync(client, key, project, "queued@example.com");
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("function_triggers", Cancel);
        Assert.Equal(1, await FiringsAsync(owner, project));
        await JsonAsync(await client.SendAsync(Triggers(HttpMethod.Patch, admin, project, $"/{trigger}", new { enabled = false }), Cancel), HttpStatusCode.OK, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0, await FiringsAsync(owner, project));
        Assert.Single(await TriggeredRunsAsync(owner, project));
    }

    // covers: AC-9, AC-10, AC-14
    [Fact]
    public async Task A_due_cron_trigger_calls_the_function_with_its_body_and_a_missing_trigger_removes_its_schedule()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Cron", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller);
        var trigger = (await client.CreateTriggerAsync(admin, project, new { kind = "cron", cron = "*/5 * * * *", time_zone = "Asia/Tokyo" })).GetProperty("id").GetString()!;

        await ExecuteAsync(owner, "UPDATE core.schedules SET next_run_at = now() - interval '1 second' WHERE name LIKE 'functions.trigger:%'", Cancel);
        await host.Scheduler().TickSchedulesOnceAsync(Cancel);
        Assert.Equal($$"""{"trigger_id": "{{trigger}}"}""",
            await ScalarAsync<string>(owner, "SELECT payload::text FROM core.jobs WHERE kind = 'functions.fire_cron'", Cancel));
        await host.Jobs().RunJobsOnceAsync(Cancel);

        var invocation = Assert.Single(executor.Invocations);
        var headers = invocation.Request.Headers!;
        Assert.Equal("cron", headers["Orvano-Trigger"]);
        Assert.Equal(trigger, headers["Orvano-Trigger-Id"]);
        Assert.Equal("system", headers["Orvano-Caller"]);
        Assert.False(headers.ContainsKey("Orvano-Event-Id"));
        using var body = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(invocation.Request.BodyBase64!)));
        Assert.Equal(trigger, body.RootElement.GetProperty("trigger_id").GetString());
        Assert.Equal("*/5 * * * *", body.RootElement.GetProperty("cron").GetString());
        Assert.Equal("Asia/Tokyo", body.RootElement.GetProperty("time_zone").GetString());
        Assert.True(body.RootElement.GetProperty("fired_at").GetDateTimeOffset() <= DateTimeOffset.UtcNow);
        Assert.Equal([$"ok cron system 1 {trigger}"], await TriggeredRunsAsync(owner, project));

        // A schedule left behind by a trigger that is gone deletes itself when it fires.
        await ExecuteAsync(owner, "UPDATE core.schedules SET next_run_at = now() - interval '1 second' WHERE name LIKE 'functions.trigger:%'", Cancel);
        await host.Scheduler().TickSchedulesOnceAsync(Cancel);
        await ExecuteAsync(owner, "DELETE FROM functions.triggers", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Single(executor.Invocations);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.schedules WHERE name LIKE 'functions.trigger:%'", Cancel));
    }
}
