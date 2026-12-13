using System.Net;
using System.Text;
using Orvano.Modules.Functions.Executor;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.TriggerTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0064, AC-19: no secret value, function key, event body or firing body reaches a log or a platform row.</summary>
public sealed class FunctionTriggerLeakTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Secret = "planted-trigger-secret-6a1f";
    private const string RowValue = "planted-row-value-3d9c@example.com";

    private static readonly string[] UserCreated = ["user.created"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-19, AC-18
    [Fact]
    public async Task Nothing_planted_reaches_a_log_a_job_an_idempotency_answer_a_trigger_event_an_audit_row_or_a_run()
    {
        var executor = new FakeExecutor();
        var keys = new List<string>();
        var bodies = new List<string>();
        executor.InvokeBehavior = request =>
        {
            keys.Add(request.Request.Headers!["Orvano-Key"]);
            var body = Encoding.UTF8.GetString(Convert.FromBase64String(request.Request.BodyBase64!));
            bodies.Add(body);
            var quoted = $"{body} {Secret} {request.Request.Headers["Orvano-Key"]}";
            throw new ExecutorProblemException(new Problem("https://orvano.dev/errors/sandbox.internal", "x", 500, "sandbox.internal", quoted, quoted, "", RequestId.New(), null));
        };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string>
        {
            ["Logging:LogLevel:Default"] = "Debug",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
        });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Leaks", Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/secrets", admin, project, new { name = "PLANTED", value = Secret }), Cancel),
            HttpStatusCode.OK, Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        await host.ArmTriggersAsync();
        using (var create = Triggers(HttpMethod.Post, admin, project, "", new { kind = "event", events = UserCreated, description = "Leak check" }))
        {
            create.Headers.TryAddWithoutValidation("Idempotency-Key", "trigger-" + Guid.NewGuid());
            await JsonAsync(await client.SendAsync(create, Cancel), HttpStatusCode.Created, Cancel);
        }

        await client.CreateTriggerAsync(admin, project, new { kind = "cron", cron = "* * * * *" });
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.AuthWrite]);
        using (var user = WithKey(HttpMethod.Post, "/v1/users", key, project, new { email = RowValue }))
        {
            Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(user, Cancel)).StatusCode);
        }

        await host.FireTriggersAsync();
        await ExecuteAsync(owner, "UPDATE core.schedules SET next_run_at = now() - interval '1 second' WHERE name LIKE 'functions.trigger:%'", Cancel);
        await host.Scheduler().TickSchedulesOnceAsync(Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(2, keys.Count);
        Assert.Contains(bodies, b => b.Contains(RowValue, StringComparison.Ordinal));
        Assert.Equal(0, await FiringsAsync(owner, project));
        Assert.Equal(2, (await TriggeredRunsAsync(owner, project)).Count);

        var rows = new StringBuilder();
        foreach (var (table, filter) in new[]
                 {
                     ("core.jobs", "true"), ("core.idempotency_keys", "true"), ("core.outbox_events", "type LIKE 'function_trigger.%'"),
                     ("core.events", "type LIKE 'function_trigger.%'"), ("core.audit_events", "action LIKE 'function_trigger.%'"), ("functions.runs", "true"),
                     ("functions.triggers", "true"),
                 })
        {
            rows.AppendLine(await ScalarAsync<string>(owner, $"SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM {table} t WHERE {filter}", Cancel));
        }

        var logs = host.Logs.AllText;
        Assert.Contains("Call of function", logs, StringComparison.Ordinal);
        foreach (var (where, text) in new Dictionary<string, string> { ["logs"] = logs, ["rows"] = rows.ToString() })
        {
            foreach (var planted in new[] { Secret, RowValue }.Concat(keys))
            {
                Assert.False(text.Contains(planted, StringComparison.Ordinal), $"The {where} hold {planted[..Math.Min(planted.Length, 16)]}.");
            }
        }

        // The audit row of a trigger holds only its named fields.
        var audit = await ScalarAsync<string>(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'function_trigger.created' ORDER BY occurred_at LIMIT 1", Cancel);
        foreach (var field in new[] { "function", "kind", "events", "cron", "time_zone", "description", "enabled" })
        {
            Assert.Contains($"\"{field}\"", audit, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("armed_at", audit, StringComparison.Ordinal);
    }
}
