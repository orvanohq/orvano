using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CallTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.TriggerTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0064, the edges: re-arming, unopenable secrets, a function deleted under a queued call, idempotent creates and the metric.</summary>
public sealed class FunctionTriggerEdgeTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly string[] AnyCaller = ["any"];
    private static readonly string[] UserCreated = ["user.created"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task NewUserAsync(HttpClient client, string key, string project, string email)
    {
        using var created = await client.SendAsync(WithKey(HttpMethod.Post, "/v1/users", key, project, new { email }), Cancel);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    }

    // covers: AC-7
    [Fact]
    public async Task Turning_a_trigger_back_on_never_fires_it_for_events_from_while_it_was_off()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Rearm", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller);
        await host.ArmTriggersAsync();
        var trigger = (await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated, enabled = false })).GetProperty("id").GetString()!;
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.AuthWrite]);

        // Written while off, then relayed only after the trigger is on again: armed_at is later, so it does not fire.
        await NewUserAsync(client, key, project, "while-off@example.com");
        await JsonAsync(await client.SendAsync(Triggers(HttpMethod.Patch, admin, project, $"/{trigger}", new { enabled = true }), Cancel), HttpStatusCode.OK, Cancel);
        await host.FireTriggersAsync();
        Assert.Empty(executor.Invocations);

        await NewUserAsync(client, key, project, "while-on@example.com");
        await host.FireTriggersAsync();
        Assert.Single(executor.Invocations);
    }

    // covers: AC-14
    [Fact]
    public async Task Secrets_that_will_not_open_record_secrets_unavailable_and_call_nothing()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sealed", Cancel);
        foreach (var name in new[] { "ONE", "TWO" })
        {
            await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/secrets", admin, project, new { name, value = "value-" + name }), Cancel),
                HttpStatusCode.OK, Cancel);
        }

        await client.DeployedAsync(host, admin, project, AnyCaller);
        await ExecuteAsync(postgres.SuperuserFor(owner), "UPDATE functions.secrets SET value = (SELECT value FROM functions.secrets WHERE name = 'ONE') WHERE name = 'TWO'", Cancel);
        await host.ArmTriggersAsync();
        var trigger = (await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated })).GetProperty("id").GetString()!;
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.AuthWrite]);

        await NewUserAsync(client, key, project, "sealed@example.com");
        await host.FireTriggersAsync();

        Assert.Empty(executor.Invocations);
        Assert.Equal([$"secrets_unavailable event system 1 {trigger}"], await TriggeredRunsAsync(owner, project));
        Assert.NotNull(await ScalarAsync<Guid?>(owner, "SELECT deployment_id FROM functions.runs WHERE outcome = 'secrets_unavailable'", Cancel));
        Assert.Equal(0, await FiringsAsync(owner, project));
    }

    // covers: AC-13, AC-17
    [Fact]
    public async Task A_function_deleted_while_its_call_is_queued_takes_the_firing_and_the_job_ends_with_no_run()
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Gone", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller);
        await host.ArmTriggersAsync();
        await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated });
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.AuthWrite]);

        await NewUserAsync(client, key, project, "queued@example.com");
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("function_triggers", Cancel);
        Assert.Equal(1, await FiringsAsync(owner, project));
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Fn(HttpMethod.Delete, "/hello", admin, project), Cancel)).StatusCode);
        Assert.Equal(0, await FiringsAsync(owner, project));

        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Empty(executor.Invocations);
        Assert.Empty(await TriggeredRunsAsync(owner, project));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'functions.fire_event'", Cancel));
    }

    // covers: AC-2
    [Fact]
    public async Task A_create_sent_twice_with_one_idempotency_key_makes_one_trigger()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Once", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var idempotencyKey = "trigger-" + Guid.NewGuid();

        var ids = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            using var request = Triggers(HttpMethod.Post, admin, project, "", new { kind = "cron", cron = "0 * * * *" });
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
            ids.Add((await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.Created, Cancel)).GetProperty("id").GetString()!);
        }

        Assert.Equal(ids[0], ids[1]);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM functions.triggers", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.schedules WHERE name LIKE 'functions.trigger:%'", Cancel));
    }

    // covers: AC-20
    [Fact]
    public async Task Each_firing_step_is_counted_by_kind_and_result()
    {
        var measured = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "orvano.functions.trigger_firings")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(string.Join(' ', tags.ToArray().OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => $"{t.Key}={t.Value}"))));
        listener.Start();

        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Metered", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller);
        await host.ArmTriggersAsync();
        await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated });
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.AuthWrite]);
        await NewUserAsync(client, key, project, "metered@example.com");
        await host.FireTriggersAsync();

        Assert.Contains("kind=event result=queued", measured);
        Assert.Contains("kind=event result=called", measured);
    }
}
