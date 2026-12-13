using System.Net;
using System.Text;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CallTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.TriggerTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0064, the life of a trigger past one call: a cron trigger never overlaps itself, a limit holds under a race, the
/// trim and a project delete leave nothing, and the call chain stamp never leaves the server.
/// </summary>
public sealed class FunctionTriggerLifecycleTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly string[] AnyCaller = ["any"];
    private static readonly string[] UserCreated = ["user.created"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Task MakeDueAsync(string owner) =>
        ExecuteAsync(owner, "UPDATE core.schedules SET next_run_at = now() - interval '1 second' WHERE name LIKE 'functions.trigger:%'", Cancel);

    private static Task<long> CronJobsAsync(string owner) =>
        ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'functions.fire_cron'", Cancel);

    // covers: AC-9
    [Fact]
    public async Task A_due_time_while_the_last_cron_call_is_still_queued_adds_no_second_call()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Overlap", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller);
        var trigger = (await client.CreateTriggerAsync(admin, project, new { kind = "cron", cron = "* * * * *" })).GetProperty("id").GetString()!;

        await MakeDueAsync(owner);
        await host.Scheduler().TickSchedulesOnceAsync(Cancel);
        Assert.Equal(1L, await CronJobsAsync(owner));

        // Due again before the first call ran: skipped, so it leaves neither a job nor a run.
        await MakeDueAsync(owner);
        await host.Scheduler().TickSchedulesOnceAsync(Cancel);
        Assert.Equal(1L, await CronJobsAsync(owner));

        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Single(executor.Invocations);
        Assert.Equal([$"ok cron system 1 {trigger}"], await TriggeredRunsAsync(owner, project));

        // Once the call is done, the next due time runs again.
        await MakeDueAsync(owner);
        await host.Scheduler().TickSchedulesOnceAsync(Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(2, executor.Invocations.Count);
    }

    // covers: AC-3
    [Fact]
    public async Task Creates_racing_for_the_last_slot_make_exactly_one_trigger()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor(), new Dictionary<string, string>
        {
            ["Functions:Triggers:MaxPerFunction"] = "1",
        });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Race", Cancel);
        await client.CreateFunctionAsync(admin, project);

        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            using var response = await client.SendAsync(Triggers(HttpMethod.Post, admin, project, "", new { kind = "cron", cron = "0 * * * *" }), Cancel);
            return response.StatusCode;
        }));

        Assert.Equal(1, answers.Count(s => s == HttpStatusCode.Created));
        Assert.Equal(5, answers.Count(s => s == HttpStatusCode.Conflict));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.schedules WHERE name LIKE 'functions.trigger:%'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(postgres.SuperuserFor(owner), "SELECT count(*) FROM functions.triggers", Cancel));
    }

    // covers: AC-17
    [Fact]
    public async Task The_runs_trim_deletes_a_firing_past_its_retention_and_its_job_then_calls_nothing()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Trim", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller);
        await host.ArmTriggersAsync();
        await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated });
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.AuthWrite]);

        foreach (var email in new[] { "stale@example.com", "fresh@example.com" })
        {
            using var created = await client.SendAsync(WithKey(HttpMethod.Post, "/v1/users", key, project, new { email }), Cancel);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("function_triggers", Cancel);
        Assert.Equal(2, await FiringsAsync(owner, project));

        // One firing is older than FiringRetention (1 day): its job died, so the trim takes it. The fire jobs wait meanwhile.
        var superuser = postgres.SuperuserFor(owner);
        await ExecuteAsync(superuser, """
            UPDATE functions.trigger_firings SET created_at = now() - interval '25 hours'
            WHERE id = (SELECT id FROM functions.trigger_firings ORDER BY created_at, id LIMIT 1)
            """, Cancel);
        await ExecuteAsync(superuser, "UPDATE core.jobs SET run_at = now() + interval '1 day' WHERE kind = 'functions.fire_event'", Cancel);
        await ExecuteAsync(superuser,
            "INSERT INTO core.jobs (id, kind, payload, state, run_at, attempts, created_at) VALUES (gen_random_uuid(), 'functions.trim_runs', '{}', 'queued', now() - interval '1 second', 0, now())",
            Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(1, await FiringsAsync(owner, project));

        // Both fire jobs run: the trimmed one finds no firing and calls nothing; the other calls once.
        await ExecuteAsync(superuser, "UPDATE core.jobs SET run_at = now() - interval '1 second' WHERE kind = 'functions.fire_event'", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Single(executor.Invocations);
        Assert.Single(await TriggeredRunsAsync(owner, project));
        Assert.Equal(0, await FiringsAsync(owner, project));
    }

    // covers: AC-17
    [Fact]
    public async Task A_deleted_project_loses_its_triggers_firings_and_schedules_and_another_project_keeps_its_own()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var gone = await client.CreateProjectIdAsync(admin, "Gone", Cancel);
        var kept = await client.CreateProjectIdAsync(admin, "Kept", Cancel);
        foreach (var project in new[] { gone, kept })
        {
            await client.CreateFunctionAsync(admin, project);
            await client.CreateTriggerAsync(admin, project, new { kind = "cron", cron = "0 * * * *" });
            await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated });
        }

        await host.Consumers().RunConsumerOnceAsync("functions_projects", Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{gone}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("functions_projects", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        var superuser = postgres.SuperuserFor(owner);
        Assert.Equal(2L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM functions.triggers", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.schedules WHERE name LIKE 'functions.trigger:%'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner,
            "SELECT count(*) FROM core.schedules WHERE name LIKE 'functions.trigger:%' AND project_id = $1", Cancel,
            Orvano.Wire.Ids.ProjectId.Parse(kept, null).Value));
    }

    // covers: AC-11
    [Fact]
    public async Task The_call_chain_stamp_reaches_neither_the_next_function_nor_a_webhook()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Stamp", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller, "a");
        await client.DeployedAsync(host, admin, project, AnyCaller, "b");
        await client.CreateWebhookAsync(admin, project, "http://127.0.0.1:9/hook", UserCreated);
        await host.ArmTriggersAsync();
        await host.Consumers().RunConsumerOnceAsync("webhooks", Cancel);
        await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated }, "b");

        // A guest calls a; a's key writes a user, so the event carries a's run and depth inside the server.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Call(HttpMethod.Get, project, "a"), Cancel)).StatusCode);
        var aRun = executor.LastHeaders()["Orvano-Run"];
        var aRunId = Orvano.Wire.Ids.RunId.Parse(aRun, null).Value.ToString();
        using (var created = await client.SendAsync(WithKey(HttpMethod.Post, "/v1/users", executor.LastHeaders()["Orvano-Key"], project, new { email = "stamped@example.com" }), Cancel))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        await host.FireTriggersAsync();
        await host.Consumers().RunConsumerOnceAsync("webhooks", Cancel);
        Assert.Equal(aRunId, (await ScalarAsync<Guid>(owner, "SELECT call_run_id FROM core.events WHERE type = 'user.created'", Cancel)).ToString());

        var received = Encoding.UTF8.GetString(Convert.FromBase64String(executor.Invocations.Last().Request.BodyBase64!));
        var webhookBody = await ScalarAsync<string>(postgres.SuperuserFor(owner), "SELECT body FROM webhooks.messages", Cancel);
        foreach (var body in new[] { received, webhookBody })
        {
            Assert.Contains("stamped@example.com", body, StringComparison.Ordinal);
            Assert.DoesNotContain("call_", body, StringComparison.Ordinal);
            Assert.DoesNotContain(aRun, body, StringComparison.Ordinal);
            Assert.DoesNotContain(aRunId, body, StringComparison.Ordinal);
        }
    }
}
