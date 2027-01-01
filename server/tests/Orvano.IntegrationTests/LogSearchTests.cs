using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Orvano.Contracts;
using Orvano.Modules.Logs.Partitions;
using Orvano.Modules.Logs.Search;
using Orvano.Wire;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.LogTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Searching the tenant log stream (spec 0065): filters, bounds, roles, partitions and forgetting a project.</summary>
public sealed class LogSearchTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private sealed class Probe : ILogSearchProbe
    {
        public Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? Next { get; set; }

        public Task BeforeQueryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken) =>
            Next?.Invoke(connection, transaction, cancellationToken) ?? Task.CompletedTask;
    }

    [Fact]
    public async Task Each_filter_narrows_the_search_and_a_cursor_works_only_for_its_own_search() // covers: AC-6
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Logs", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        var projectId = ProjectId.Parse(project, CultureInfo.InvariantCulture);
        var (r1, r2, f1, f2) = (RequestId.New(), RequestId.New(), FunctionId.New(), FunctionId.New());
        var now = DateTimeOffset.UtcNow;
        var log = host.Services.GetRequiredService<ITenantLog>();
        log.Write(TenantLogEntry.Request(projectId, now.AddHours(-2), r1, "GET", "/v1/a", "a.get", 200, 3, null, ActorType.ApiKey, Guid.NewGuid()));
        log.Write(TenantLogEntry.Request(projectId, now.AddMinutes(-10), r1, "GET", "/v1/a", "a.get", 200, 3, null, ActorType.ApiKey, Guid.NewGuid()));
        log.Write(TenantLogEntry.Request(projectId, now.AddMinutes(-9), r2, "GET", "/v1/b", "b.get", 404, 3, "b.not_found", ActorType.User, Guid.NewGuid()));
        log.Write(TenantLogEntry.FunctionLine(projectId, f1, RunId.New(), null, null, null, now.AddMinutes(-8), "stderr", TenantLogLevel.Error, "boom 50% off_", null));
        log.Write(TenantLogEntry.FunctionLine(projectId, f2, RunId.New(), null, null, null, now.AddMinutes(-7), "stdout", TenantLogLevel.Info, "fine", null));
        log.Write(TenantLogEntry.Request(ProjectId.Parse(other, CultureInfo.InvariantCulture), now.AddMinutes(-6), RequestId.New(), "GET", "/v1/c", "c.get", 500, 3,
            "internal.error", null, null));
        await host.FlushLogsAsync();

        static string[] Messages(List<JsonElement> entries) => [.. entries.Select(e => e.Text("message")!)];

        // Newest first, one hour back by default; the other project's entry and the search's own requests never show.
        var all = await client.SearchLogsAsync(admin, project);
        Assert.Equal(["fine", "boom 50% off_", "GET /v1/b 404 in 3 ms (b.not_found)", "GET /v1/a 200 in 3 ms"], Messages(all));
        Assert.Equal(["boom 50% off_", "GET /v1/b 404 in 3 ms (b.not_found)"], Messages(await client.SearchLogsAsync(admin, project, "level=warn")));
        Assert.Equal(["boom 50% off_"], Messages(await client.SearchLogsAsync(admin, project, "level=error&service=functions")));
        Assert.Equal(["boom 50% off_"], Messages(await client.SearchLogsAsync(admin, project, "q=50%25%20OFF_")));
        Assert.Empty(await client.SearchLogsAsync(admin, project, "q=0_"));
        Assert.Equal(["fine"], Messages(await client.SearchLogsAsync(admin, project, $"function={f2}")));
        Assert.Equal(2, (await client.SearchLogsAsync(admin, project, $"request_id={r1}&order=asc")).Count);
        Assert.Single(await client.SearchLogsAsync(admin, project, $"request_id={r2}"));

        // Paging.
        var first = await JsonAsync(await client.SendAsync(Logs(admin, project, "service=functions&limit=1"), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("fine", first.GetProperty("data")[0].Text("message"));
        var cursor = Uri.EscapeDataString(first.GetProperty("next_cursor").GetString()!);
        var second = await JsonAsync(await client.SendAsync(Logs(admin, project, $"service=functions&limit=1&cursor={cursor}"), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("boom 50% off_", second.GetProperty("data")[0].Text("message"));
        await ProblemAsync(await client.SendAsync(Logs(admin, project, $"service=api&limit=1&cursor={cursor}"), Cancel), HttpStatusCode.BadRequest,
            "pagination.cursor_invalid");
        await ProblemAsync(await client.SendAsync(Logs(admin, other, $"service=functions&limit=1&cursor={cursor}"), Cancel), HttpStatusCode.BadRequest,
            "pagination.cursor_invalid");

        // Bounds and bad values.
        var since = Uri.EscapeDataString(now.AddDays(-2).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        await ProblemAsync(await client.SendAsync(Logs(admin, project, $"since={since}"), Cancel), (HttpStatusCode)422, "logs.range_too_wide");
        Assert.Equal(2, (await client.SearchLogsAsync(admin, project, $"request_id={r1}&since={since}")).Count);
        var until = Uri.EscapeDataString(now.AddHours(-3).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        var late = Uri.EscapeDataString(now.AddHours(-2).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        await ProblemAsync(await client.SendAsync(Logs(admin, project, $"since={late}&until={until}"), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        foreach (var early in new[] { "until=0001-01-01T00:00:00Z", $"until=0001-01-03T00:00:00Z&request_id={r1}" })
        {
            await ProblemAsync(await client.SendAsync(Logs(admin, project, early), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        }

        var bad = await ProblemAsync(await client.SendAsync(ContractCheck.Skip(Logs(admin, project, "level=loud&service=db&request_id=nope")), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(3, bad.GetProperty("errors").EnumerateArray().Count());
    }

    [Fact]
    public async Task Any_member_may_search_but_no_key_or_agent_and_no_credential_reaches_the_stream() // covers: AC-5, AC-4
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Logs", Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel);

        Assert.Empty(await client.SearchLogsAsync(viewer, project));
        await ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/logs", key, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        using (var refused = await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/logs", agent, project), Cancel))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        // A refused credential establishes no project, so its request writes nothing (AC-1); the agent's tool call does,
        // as its own operation, and no credential reaches the stream.
        await using (var mcp = await host.McpAsync(agent, Cancel))
        {
            var overview = await mcp.CallToolAsync("get_project_overview", cancellationToken: Cancel);
            Assert.False(overview.IsError, overview.Text());
        }

        await host.FlushLogsAsync();
        var entries = await client.SearchLogsAsync(admin, project, "order=asc");
        Assert.DoesNotContain(entries, e => e.Text("operation") == "log.list");
        Assert.Contains(entries, e => e.Text("actor_type") == "agent" && e.Text("operation") == "project.get_overview" && e.Text("route") == "/v1/project/overview");
        Assert.Contains(entries, e => e.Text("operation") == "api_key.create" && e.Text("route") == "/v1/api_keys");
        var raw = string.Join("\n", entries.Select(e => e.GetRawText()));
        foreach (var secret in new[] { key, agent, admin.Cookie, viewer.Cookie, admin.Csrf })
        {
            Assert.DoesNotContain(secret, raw, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("ork_", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("ora_", raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_search_is_limited_per_caller_bounded_in_time_and_in_how_many_run_at_once() // covers: AC-7
    {
        var probe = new Probe();

        // The per caller limit counts in fixed clock minutes, so a real clock crossing a minute between the first and the
        // fourth search would reset the count; the clock stands still so all four land in one minute.
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, _, admin) = await StartAsync(postgres, Cancel,
            new Dictionary<string, string> { ["Logs:Search:PerMinute"] = "3", ["Logs:Search:MaxConcurrent"] = "1", ["Logs:Search:Timeout"] = "00:00:01" },
            services =>
            {
                services.AddSingleton<ILogSearchProbe>(probe);
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Logs", Cancel);

        // Too slow: the statement timeout cancels it.
        probe.Next = async (connection, transaction, ct) =>
        {
            await using var sleep = new NpgsqlCommand("SELECT pg_sleep(3)", connection, transaction);
            await sleep.ExecuteNonQueryAsync(ct);
        };
        await ProblemAsync(await client.SendAsync(Logs(admin, project), Cancel), (HttpStatusCode)422, "logs.search_too_broad");

        // One slot: a second search while the first holds it is busy.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        probe.Next = async (_, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var held = client.SendAsync(Logs(admin, project), Cancel);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), Cancel);
        using (var busy = await client.SendAsync(Logs(admin, project), Cancel))
        {
            await ProblemAsync(busy, HttpStatusCode.ServiceUnavailable, "logs.busy");
            Assert.Equal("1", busy.Headers.GetValues("Retry-After").Single());
        }

        release.SetResult();
        using (var done = await held)
        {
            Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        }

        // Three searches a minute (the busy one counted): the fourth is refused with the shared rate limit code.
        probe.Next = null;
        using var limited = await client.SendAsync(Logs(admin, project), Cancel);
        await ProblemAsync(limited, HttpStatusCode.TooManyRequests, "rate_limit.exceeded");
        Assert.InRange(int.Parse(limited.Headers.GetValues("Retry-After").Single(), CultureInfo.InvariantCulture), 1, 60);
    }

    [Fact]
    public async Task A_request_never_waits_on_the_log_table() // covers: AC-10
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Logs", Cancel);

        await using (var locker = new NpgsqlConnection(postgres.SuperuserFor(owner)))
        {
            await locker.OpenAsync(Cancel);
            await using var tx = await locker.BeginTransactionAsync(Cancel);
            await using (var command = new NpgsqlCommand("LOCK TABLE logs.entries IN ACCESS EXCLUSIVE MODE", locker, tx))
            {
                await command.ExecuteNonQueryAsync(Cancel);
            }

            for (var i = 0; i < 3; i++)
            {
                var started = DateTimeOffset.UtcNow;
                using var answer = await client.SendAsync(InProject(HttpMethod.Get, "/v1/api_keys", admin, project), Cancel);
                Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
                Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(3), "A request waited on the locked log table.");
            }

            await tx.RollbackAsync(Cancel);
        }

        await host.FlushLogsAsync();
        Assert.Equal(3, (await client.SearchLogsAsync(admin, project, "service=api")).Count);
    }

    [Fact]
    public async Task Day_partitions_are_made_ahead_and_dropped_whole_after_the_retention_and_a_deleted_project_is_forgotten() // covers: AC-11, AC-12
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        string[] ahead = [.. Enumerable.Range(-1, 4).Select(d => LogPartitions.NameOf(today.AddDays(d)))];
        Assert.Equal(ahead, await PartitionsAsync(superuser));

        // Retention 7 days: a day goes once its end is 7 days old.
        foreach (var day in new[] { today.AddDays(-9), today.AddDays(-7) })
        {
            await ExecuteAsync(superuser, $"CREATE TABLE logs.{LogPartitions.NameOf(day)} PARTITION OF logs.entries FOR VALUES FROM ('{day:yyyy-MM-dd}') TO ('{day.AddDays(1):yyyy-MM-dd}')", Cancel);
        }

        Assert.Equal(1, await host.Services.GetRequiredService<LogPartitions>().DropExpiredAsync(Cancel));
        Assert.Equal([LogPartitions.NameOf(today.AddDays(-7)), .. ahead], await PartitionsAsync(superuser));

        // Forget: project.deleted removes the project's entries and no other's.
        var gone = await client.CreateProjectIdAsync(admin, "Gone", Cancel);
        var kept = await client.CreateProjectIdAsync(admin, "Kept", Cancel);
        await host.Consumers().RunConsumerOnceAsync("logs", Cancel);
        var log = host.Services.GetRequiredService<ITenantLog>();
        foreach (var project in new[] { gone, kept })
        {
            for (var i = 0; i < 3; i++)
            {
                log.Write(TenantLogEntry.Request(ProjectId.Parse(project, CultureInfo.InvariantCulture), DateTimeOffset.UtcNow, RequestId.New(), "GET", "/v1/x", "x.get",
                    200, 1, null, null, null));
            }
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{gone}", admin), Cancel)).StatusCode);
        await host.FlushLogsAsync();
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("logs", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM logs.entries WHERE project_id = $1", Cancel,
            ProjectId.Parse(gone, CultureInfo.InvariantCulture).Value));
        Assert.Equal(3L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM logs.entries WHERE project_id = $1", Cancel,
            ProjectId.Parse(kept, CultureInfo.InvariantCulture).Value));
    }

    private static async Task<List<string>> PartitionsAsync(string connectionString) =>
        await ColumnAsync(connectionString, """
            SELECT c.relname FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid
            WHERE i.inhparent = 'logs.entries'::regclass ORDER BY c.relname
            """, Cancel);
}
