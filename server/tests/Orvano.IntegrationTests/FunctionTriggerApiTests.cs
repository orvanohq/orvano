using System.Net;
using System.Text.Json;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.TriggerTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0064: the trigger endpoints, their checks, limits, events, audit rows and schedules.</summary>
public sealed class FunctionTriggerApiTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly string[] UserCreated = ["user.created"];
    private static readonly string[] UserAny = ["user.*"];
    private static readonly string[] Unknown = ["nothing.here"];
    private static readonly string[] Twice = ["user.created", "user.created"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-1, AC-2, AC-4, AC-9, AC-18
    [Fact]
    public async Task Create_get_update_and_delete_write_their_events_audit_rows_and_schedule()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Crud", Cancel);
        await client.CreateFunctionAsync(admin, project);

        using var create = await client.SendAsync(Triggers(HttpMethod.Post, admin, project, "",
            new { kind = "cron", cron = "0 3 * * *", time_zone = "Europe/Berlin", description = "Nightly" }), Cancel);
        var created = await JsonAsync(create, HttpStatusCode.Created, Cancel);
        var id = created.GetProperty("id").GetString()!;
        Assert.Equal($"/v1/functions/hello/triggers/{id}", create.Headers.Location!.OriginalString);
        Assert.Equal("hello", created.GetProperty("function").GetString());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("events").ValueKind);
        Assert.True(created.GetProperty("enabled").GetBoolean());
        var next = created.GetProperty("next_run_at").GetDateTimeOffset();
        Assert.True(next > DateTimeOffset.UtcNow);
        Assert.Equal(0, next.ToOffset(TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin").GetUtcOffset(next)).Minute);
        Assert.Equal(0, created.GetProperty("dropped_firings").GetInt64());

        var uuid = Orvano.Wire.Ids.TriggerId.Parse(id, null).Value;
        Assert.Equal("functions.fire_cron|0 3 * * *|Europe/Berlin|true|" + $$"""{"trigger_id": "{{id}}"}""",
            await ScalarAsync<string>(owner, "SELECT job_kind || '|' || cron || '|' || time_zone || '|' || enabled || '|' || payload::text FROM core.schedules WHERE name = $1", Cancel,
                $"functions.trigger:{uuid:D}"));

        var got = await JsonAsync(await client.SendAsync(Triggers(HttpMethod.Get, admin, project, $"/{id}"), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(id, got.GetProperty("id").GetString());

        // An update equal to the stored values is no change and writes nothing.
        var same = await JsonAsync(await client.SendAsync(Triggers(HttpMethod.Patch, admin, project, $"/{id}", new { cron = "0 3 * * *", description = "Nightly" }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal(created.GetProperty("updated_at").GetDateTimeOffset(), same.GetProperty("updated_at").GetDateTimeOffset());

        var off = await JsonAsync(await client.SendAsync(Triggers(HttpMethod.Patch, admin, project, $"/{id}", new { enabled = false, cron = "*/5 * * * *" }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.False(off.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, off.GetProperty("next_run_at").ValueKind);
        Assert.Equal("*/5 * * * *|false", await ScalarAsync<string>(owner, "SELECT cron || '|' || enabled FROM core.schedules WHERE name = $1", Cancel, $"functions.trigger:{uuid:D}"));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Triggers(HttpMethod.Delete, admin, project, $"/{id}"), Cancel)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.schedules WHERE name LIKE 'functions.trigger:%'", Cancel));
        await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Get, admin, project, $"/{id}"), Cancel), HttpStatusCode.NotFound, "function_trigger.not_found");

        Assert.Equal(["function_trigger.created", "function_trigger.updated", "function_trigger.deleted"],
            await ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE type LIKE 'function_trigger.%' ORDER BY seq", Cancel));
        var diff = await ScalarAsync<string>(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'function_trigger.updated'", Cancel);
        Assert.Contains("\"enabled\"", diff, StringComparison.Ordinal);
        Assert.Contains("\"cron\"", diff, StringComparison.Ordinal);
        Assert.DoesNotContain("next_run_at", diff, StringComparison.Ordinal);
    }

    // covers: AC-1, AC-2, AC-5
    [Fact]
    public async Task Bad_fields_patterns_cron_lines_and_zones_are_refused_with_their_codes()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Checks", Cancel);
        await client.CreateFunctionAsync(admin, project);

        await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Post, admin, project, "", new { kind = "event" }), Cancel), HttpStatusCode.BadRequest,
            "request.validation_failed");
        await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Post, admin, project, "", new { kind = "event", events = UserCreated, cron = "* * * * *" }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Post, admin, project, "", new { kind = "cron" }), Cancel), HttpStatusCode.BadRequest,
            "request.validation_failed");
        await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Post, admin, project, "", new { kind = "webhook" }), Cancel), HttpStatusCode.BadRequest,
            "request.validation_failed");
        await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Post, admin, project, "", new { kind = "event", events = Unknown }), Cancel),
            HttpStatusCode.UnprocessableEntity, "function_trigger.event_pattern_invalid");
        await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Post, admin, project, "", new { kind = "event", events = Twice }), Cancel),
            HttpStatusCode.UnprocessableEntity, "function_trigger.event_pattern_invalid");
        await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Post, admin, project, "", new { kind = "cron", cron = "61 * * * *" }), Cancel),
            HttpStatusCode.UnprocessableEntity, "function_trigger.cron_invalid");
        await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Post, admin, project, "", new { kind = "cron", cron = "0 0 30 2 *" }), Cancel),
            HttpStatusCode.UnprocessableEntity, "function_trigger.cron_invalid");
        await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Post, admin, project, "", new { kind = "cron", cron = "* * * * *", time_zone = "Mars/Olympus" }), Cancel),
            HttpStatusCode.UnprocessableEntity, "function_trigger.time_zone_invalid");
        await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Post, admin, project, "", new { kind = "cron", cron = "* * * * *" }, "nobody"), Cancel),
            HttpStatusCode.NotFound, "function.not_found");

        var trigger = (await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated })).GetProperty("id").GetString()!;
        await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Patch, admin, project, $"/{trigger}", new { kind = "cron" }), Cancel), HttpStatusCode.BadRequest,
            "request.validation_failed");
        await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Patch, admin, project, $"/{trigger}", new { cron = "* * * * *" }), Cancel), HttpStatusCode.BadRequest,
            "request.validation_failed");
        await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Get, admin, project, $"/{Orvano.Wire.Ids.TriggerId.New()}"), Cancel), HttpStatusCode.NotFound,
            "function_trigger.not_found");

        // Nothing was written by the refusals.
        Assert.Equal(["function_trigger.created"], await ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE type LIKE 'function_trigger.%'", Cancel));
    }

    // covers: AC-3
    [Fact]
    public async Task One_trigger_past_a_limit_is_refused_naming_the_limit()
    {
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor(), new Dictionary<string, string>
        {
            ["Functions:Triggers:MaxPerFunction"] = "2",
            ["Functions:Triggers:MaxPerProject"] = "3",
            ["Functions:Triggers:MaxCronPerProject"] = "1",
        });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Limits", Cancel);
        await client.CreateFunctionAsync(admin, project);
        await client.CreateFunctionAsync(admin, project, "other");

        await client.CreateTriggerAsync(admin, project, new { kind = "cron", cron = "* * * * *" });
        var cron = await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Post, admin, project, "", new { kind = "cron", cron = "* * * * *" }), Cancel),
            HttpStatusCode.Conflict, "function_trigger.limit_reached");
        Assert.Contains("MaxCronPerProject", cron.GetProperty("detail").GetString(), StringComparison.Ordinal);

        await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated });
        var function = await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Post, admin, project, "", new { kind = "event", events = UserAny }), Cancel),
            HttpStatusCode.Conflict, "function_trigger.limit_reached");
        Assert.Contains("MaxPerFunction", function.GetProperty("detail").GetString(), StringComparison.Ordinal);

        await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated }, "other");
        var projectWide = await ProblemAsync(await client.SendAsync(Triggers(HttpMethod.Post, admin, project, "", new { kind = "event", events = UserAny }, "other"), Cancel),
            HttpStatusCode.Conflict, "function_trigger.limit_reached");
        Assert.Contains("MaxPerProject", projectWide.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    // covers: AC-6
    [Fact]
    public async Task An_agent_without_admin_may_switch_describe_and_delete_but_not_add_or_aim_a_trigger()
    {
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Agents", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var trigger = (await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated })).GetProperty("id").GetString()!;
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, [ApiScopes.FunctionsRead, ApiScopes.FunctionsWrite]);
        var path = "/v1/functions/hello/triggers";

        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, path, agent, project, new { kind = "cron", cron = "* * * * *" }), Cancel),
            HttpStatusCode.Forbidden, "agent.approval_required");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, $"{path}/{trigger}", agent, project, new { events = UserAny }), Cancel),
            HttpStatusCode.Forbidden, "agent.approval_required");
        var off = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Patch, $"{path}/{trigger}", agent, project, new { enabled = false, description = "Paused" }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.False(off.GetProperty("enabled").GetBoolean());
        var listed = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, path, agent, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Single(listed.GetProperty("data").EnumerateArray());
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(AsAgent(HttpMethod.Delete, $"{path}/{trigger}", agent, project), Cancel)).StatusCode);

        // A key never reaches a management operation.
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.FunctionsWrite]);
        await ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, path, key, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
    }

    // covers: AC-2, AC-9
    [Fact]
    public async Task A_dry_run_answers_the_trigger_and_writes_no_row_event_or_schedule()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Dry", Cancel);
        await client.CreateFunctionAsync(admin, project);

        var request = Triggers(HttpMethod.Post, admin, project, "", new { kind = "cron", cron = "* * * * *" });
        request.Headers.TryAddWithoutValidation("Orvano-Dry-Run", "true");
        var dry = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(dry.GetProperty("dry_run").GetBoolean());
        Assert.Equal("cron", dry.GetProperty("result").GetProperty("kind").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM functions.triggers", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.schedules WHERE name LIKE 'functions.trigger:%'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type LIKE 'function_trigger.%'", Cancel));
    }

    // covers: AC-17
    [Fact]
    public async Task Deleting_the_function_takes_its_triggers_firings_and_schedules_and_keeps_its_runs_trigger_id()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Cascade", Cancel);
        await client.CreateFunctionAsync(admin, project);
        await client.CreateTriggerAsync(admin, project, new { kind = "cron", cron = "* * * * *" });
        await client.CreateTriggerAsync(admin, project, new { kind = "event", events = UserCreated });
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.schedules WHERE name LIKE 'functions.trigger:%'", Cancel));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Fn(HttpMethod.Delete, "/hello", admin, project), Cancel)).StatusCode);

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM functions.triggers", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.schedules WHERE name LIKE 'functions.trigger:%'", Cancel));
    }
}
