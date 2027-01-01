using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Usage.Cleanup;
using Orvano.Modules.Usage.Counting;
using Orvano.Modules.Usage.Measuring;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CallTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Per project usage counts end to end (spec 0084): counting, the flush, the measure, the reads and the cleanup.</summary>
public sealed class UsageTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static ProjectId Id(string project) => ProjectId.Parse(project, CultureInfo.InvariantCulture);

    private static Task<int> FlushAsync(OrvanoAppFactory host) => host.Services.GetRequiredService<UsageFlusher>().FlushNowAsync(Cancel);

    private static async Task<JsonElement> UsageAsync(HttpClient client, TestSession session, string project, string query = "") =>
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/usage" + query, session, project), Cancel), HttpStatusCode.OK, Cancel);

    [Fact]
    public async Task App_requests_count_and_console_reads_do_not() // covers: AC-1, AC-4, AC-6
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Counted", Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel);
        await FlushAsync(host);

        // Three server requests (a missing table answers 404, still a request) and management reads, which never count.
        for (var i = 0; i < 3; i++)
        {
            using var response = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/db/default/missing", key, project), Cancel);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        await UsageAsync(client, admin, project);
        using (await client.SendAsync(InProject(HttpMethod.Get, "/v1/realtime/stats", admin, project), Cancel))
        {
        }

        // A 500 is an error; the count goes through the same counter the capture uses.
        host.Services.GetRequiredService<IUsageCounter>().Request(Id(project), 500, DateTimeOffset.UtcNow);
        await FlushAsync(host);

        var usage = await UsageAsync(client, admin, project);
        Assert.Equal("24h", usage.GetProperty("window").GetString());
        Assert.Equal(4, usage.GetProperty("requests").GetInt64());
        Assert.Equal(1, usage.GetProperty("errors").GetInt64());
        var hours = usage.GetProperty("hours").EnumerateArray().ToList();
        Assert.Equal(24, hours.Count);
        Assert.Equal(4, hours[^1].GetProperty("requests").GetInt64());
        Assert.Equal(usage.GetProperty("since").GetDateTimeOffset(), hours[0].GetProperty("at").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, usage.GetProperty("users").ValueKind);
        Assert.Equal(JsonValueKind.Null, usage.GetProperty("measured_at").ValueKind);
        Assert.Equal("healthy", usage.GetProperty("health").GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_realtime_socket_counts_once_in_the_hour_it_closes() // covers: AC-1
    {
        var clock = new ManualClock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var (host, _, admin) = await PermissionTestSupport.StartWithRowsAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Sockets", Cancel);
        await host.StartRealtimeAsync();
        await FlushAsync(host);

        var (socket, _) = await host.SignedInAsync(project, null);
        await FlushAsync(host);
        Assert.Equal(0, (await UsageAsync(client, admin, project)).GetProperty("requests").GetInt64());

        clock.Advance(TimeSpan.FromHours(3));
        await socket.DisposeAsync();
        var until = DateTime.UtcNow.AddSeconds(20);
        JsonElement usage;
        do
        {
            Assert.True(DateTime.UtcNow < until, "The closed socket was not counted.");
            await Task.Delay(50, Cancel);
            await FlushAsync(host);
            usage = await UsageAsync(client, admin, project);
        }
        while (usage.GetProperty("requests").GetInt64() == 0);

        Assert.Equal(1, usage.GetProperty("requests").GetInt64());
        Assert.Equal(0, usage.GetProperty("errors").GetInt64());
        Assert.Equal(1, usage.GetProperty("hours").EnumerateArray().Last().GetProperty("requests").GetInt64());
    }

    [Fact]
    public async Task A_thrown_500_counts_an_error_and_a_429_counts_a_request() // covers: AC-1
    {
        // A whole second clock keeps the three allowed calls in one rate limit window.
        var clock = new ManualClock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel, new Dictionary<string, string> { ["Api:RateLimits:Server"] = "3" }, clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Failing", Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel);
        await FlushAsync(host);

        // The handler throws: the capture sees the 500 the error handler answers.
        using (var thrown = await client.SendAsync(ContractCheck.Skip(WithKey(HttpMethod.Post, "/v1/test/keys/throw", key, project)), Cancel))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, thrown.StatusCode);
        }

        for (var i = 0; i < 2; i++)
        {
            using var ok = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/read", key, project), Cancel);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        // The fourth call in the window is refused, and still counts as a request, not an error.
        using (var limited = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/read", key, project), Cancel))
        {
            await ApiTestHost.ProblemAsync(limited, HttpStatusCode.TooManyRequests, "rate_limit.exceeded");
        }

        await FlushAsync(host);
        var usage = await UsageAsync(client, admin, project);
        Assert.Equal(4, usage.GetProperty("requests").GetInt64());
        Assert.Equal(1, usage.GetProperty("errors").GetInt64());
    }

    [Fact]
    public async Task Flushes_add_up_and_a_deleted_project_is_forgotten() // covers: AC-4, AC-9
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Added", Cancel);
        var gone = await client.CreateProjectIdAsync(admin, "Gone", Cancel);
        await host.Consumers().RunConsumerOnceAsync("usage_projects", Cancel);
        var counter = host.Services.GetRequiredService<IUsageCounter>();
        var now = DateTimeOffset.UtcNow;

        for (var round = 0; round < 2; round++)
        {
            for (var i = 0; i < 3; i++)
            {
                counter.Request(Id(project), 200, now);
            }

            await FlushAsync(host);
        }

        Assert.Equal(6L, await ScalarAsync<long>(owner, "SELECT requests FROM usage.hours WHERE project_id = $1", Cancel, Id(project).Value));

        // A deleted project gets no row from a late flush, and its rows leave with usage.forget_project.
        counter.Request(Id(gone), 200, now);
        await FlushAsync(host);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{gone}", admin), Cancel)).StatusCode);
        counter.Request(Id(gone), 200, now);
        await FlushAsync(host);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT requests FROM usage.hours WHERE project_id = $1", Cancel, Id(gone).Value));
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("usage_projects", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM usage.hours WHERE project_id = $1", Cancel, Id(gone).Value));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM usage.hours WHERE project_id = $1", Cancel, Id(project).Value));
    }

    [Fact]
    public async Task The_measure_writes_users_storage_and_failing_webhooks_and_domains() // covers: AC-5, AC-6, AC-8
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var projectId = Id(project);
        foreach (var email in new[] { "ada@example.com", "bob@example.com", "cy@example.com" })
        {
            await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Post, "/v1/users", key, project, new { email }), Cancel), HttpStatusCode.Created, Cancel);
        }

        await ExecuteAsync(owner, "UPDATE auth.users SET last_sign_in_at = now() - interval '1 hour' WHERE project_id = $1 AND email = 'ada@example.com'", Cancel, projectId.Value);
        await ExecuteAsync(owner, "UPDATE auth.users SET last_sign_in_at = now() - interval '2 days' WHERE project_id = $1 AND email = 'bob@example.com'", Cancel, projectId.Value);
        await client.UploadAsync(key, project, StorageTestSupport.Png);
        await client.UploadAsync(key, project, StorageTestSupport.Png, name: "second.png");

        string[] events = ["user.created"];
        foreach (var path in new[] { "a", "b", "c" })
        {
            await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/webhooks", admin, project, new { url = $"https://hooks.example.com/{path}", events }), Cancel),
                HttpStatusCode.Created, Cancel);
        }

        await ExecuteAsync(owner, "UPDATE webhooks.endpoints SET failing_since = now() WHERE project_id = $1 AND url LIKE '%/a'", Cancel, projectId.Value);
        await ExecuteAsync(owner, "UPDATE webhooks.endpoints SET enabled = false, disabled_reason = 'failing', disabled_at = now() WHERE project_id = $1 AND url LIKE '%/b'",
            Cancel, projectId.Value);
        await ExecuteAsync(owner,
            """
            INSERT INTO sites.domains (id, project_id, domain, status, verification_token, pending_since, verified_at, failing_since, created_at, updated_at)
            VALUES (gen_random_uuid(), $1, 'shop.example.com', 'verified', repeat('a', 32), now(), now(), now(), now(), now()),
                   (gen_random_uuid(), $1, 'blog.example.com', 'verified', repeat('b', 32), now(), now(), NULL, now(), now())
            """, Cancel, projectId.Value);

        await ActivatorUtilities.CreateInstance<MeasureJob>(host.Services).MeasureAsync(projectId, Cancel);

        var day = await UsageAsync(client, admin, project);
        Assert.Equal((3L, 1L), (day.GetProperty("users").GetProperty("total").GetInt64(), day.GetProperty("users").GetProperty("active").GetInt64()));
        Assert.Equal(2L, day.GetProperty("storage").GetProperty("files").GetInt64());
        Assert.Equal(2L * StorageTestSupport.Png.Length, day.GetProperty("storage").GetProperty("bytes").GetInt64());
        Assert.NotEqual(JsonValueKind.Null, day.GetProperty("measured_at").ValueKind);
        var health = day.GetProperty("health");
        Assert.Equal("attention", health.GetProperty("status").GetString());
        Assert.Equal(["failing_webhooks:2", "failing_domains:1"],
            health.GetProperty("issues").EnumerateArray().Select(i => $"{i.GetProperty("kind").GetString()}:{i.GetProperty("count").GetInt64()}"));

        var week = await UsageAsync(client, admin, project, "?window=7d");
        Assert.Equal(2L, week.GetProperty("users").GetProperty("active").GetInt64());
        Assert.Equal(168, week.GetProperty("hours").GetArrayLength());
    }

    [Fact]
    public async Task One_project_failing_its_write_holds_up_no_other_and_keeps_its_counts_and_its_last_measure() // covers: AC-4, AC-5
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var stuck = Id(await client.CreateProjectIdAsync(admin, "Stuck", Cancel));
        var fine = Id(await client.CreateProjectIdAsync(admin, "Fine", Cancel));
        await FlushAsync(host);

        // The hold throws for one project only, as a timeout or a lost connection would.
        var directory = new FailingHold(host.Services.GetRequiredService<IProjectDirectory>()) { Failing = stuck };
        var flusher = ActivatorUtilities.CreateInstance<UsageFlusher>(host.Services, directory);
        var counter = host.Services.GetRequiredService<IUsageCounter>();
        var now = DateTimeOffset.UtcNow;
        counter.Request(stuck, 200, now);
        counter.Request(stuck, 503, now);
        counter.Request(fine, 200, now);

        Assert.Equal(1, await flusher.FlushNowAsync(Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT coalesce(sum(requests), 0)::bigint FROM usage.hours WHERE project_id = $1", Cancel, fine.Value));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM usage.hours WHERE project_id = $1", Cancel, stuck.Value));

        // Once the hold works again, the counts that waited are written whole.
        directory.Failing = null;
        Assert.Equal(1, await flusher.FlushNowAsync(Cancel));
        Assert.Equal((2L, 1L), (await ScalarAsync<long>(owner, "SELECT sum(requests)::bigint FROM usage.hours WHERE project_id = $1", Cancel, stuck.Value),
            await ScalarAsync<long>(owner, "SELECT sum(errors)::bigint FROM usage.hours WHERE project_id = $1", Cancel, stuck.Value)));

        // Measure: a write failing for one project leaves the run going, and a source that throws keeps the last row.
        var measure = ActivatorUtilities.CreateInstance<MeasureJob>(host.Services, directory);
        await measure.MeasureAsync(stuck, Cancel);
        var measuredAt = await ScalarAsync<DateTime>(owner, "SELECT measured_at FROM usage.gauges WHERE project_id = $1", Cancel, stuck.Value);

        directory.Failing = stuck;
        await measure.HandleAsync(new JobContext<NoPayload>(JobId.New(), new NoPayload(), 1, null, null, DateTimeOffset.UtcNow), Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM usage.gauges WHERE project_id = $1", Cancel, fine.Value));
        Assert.Equal(measuredAt, await ScalarAsync<DateTime>(owner, "SELECT measured_at FROM usage.gauges WHERE project_id = $1", Cancel, stuck.Value));

        directory.Failing = null;
        var throwing = ActivatorUtilities.CreateInstance<MeasureJob>(host.Services, (IFailingDomains)new ThrowingDomains());
        await throwing.MeasureAsync(stuck, Cancel);
        Assert.Equal(measuredAt, await ScalarAsync<DateTime>(owner, "SELECT measured_at FROM usage.gauges WHERE project_id = $1", Cancel, stuck.Value));
    }

    private sealed class FailingHold(IProjectDirectory inner) : IProjectDirectory
    {
        public ProjectId? Failing { get; set; }

        public Task<ProjectSummary?> FindAsync(ProjectId projectId, CancellationToken cancellationToken) => inner.FindAsync(projectId, cancellationToken);

        public Task<IReadOnlyList<ProjectSummary>> ListAsync(CancellationToken cancellationToken) => inner.ListAsync(cancellationToken);

        public Task<bool> HoldAsync(DbConnection connection, DbTransaction transaction, ProjectId projectId, CancellationToken cancellationToken) =>
            projectId == Failing ? throw new TimeoutException("planted") : inner.HoldAsync(connection, transaction, projectId, cancellationToken);

        public bool IsRegisteredWebOrigin(ProjectId projectId, string origin) => inner.IsRegisteredWebOrigin(projectId, origin);

        public bool IsRegisteredAppScheme(ProjectId projectId, string scheme) => inner.IsRegisteredAppScheme(projectId, scheme);
    }

    private sealed class ThrowingDomains : IFailingDomains
    {
        public Task<int> CountAsync(ProjectId projectId, CancellationToken cancellationToken) => throw new InvalidOperationException("planted");
    }

    [Fact]
    public async Task The_window_and_the_project_ids_are_checked_and_the_list_is_for_members_only() // covers: AC-6, AC-7, AC-8
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Listed", Cancel);
        var busy = await client.CreateProjectIdAsync(admin, "Busy", Cancel);
        var gone = await client.CreateProjectIdAsync(admin, "Gone", Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{gone}", admin), Cancel)).StatusCode);

        var problem = await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/usage?window=30d", admin, project), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("window", problem.GetProperty("errors")[0].GetProperty("field").GetString());

        // 200 requests with 12 errors over the last two hours is an issue; the busy project is attention, the other healthy.
        var counter = host.Services.GetRequiredService<IUsageCounter>();
        for (var i = 0; i < 200; i++)
        {
            counter.Request(Id(busy), i < 12 ? 503 : 200, DateTimeOffset.UtcNow);
        }

        await FlushAsync(host);
        var list = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, $"/v1/usage/projects?project_ids={busy},{gone},{project}", admin), Cancel),
            HttpStatusCode.OK, Cancel);
        var data = list.GetProperty("data").EnumerateArray().ToList();
        Assert.Equal([busy, project], data.Select(d => d.GetProperty("project_id").GetString()));
        Assert.Equal(200L, data[0].GetProperty("requests").GetInt64());
        var issue = Assert.Single(data[0].GetProperty("health").GetProperty("issues").EnumerateArray());
        Assert.Equal(("error_rate", 12L, 200L), (issue.GetProperty("kind").GetString(), issue.GetProperty("count").GetInt64(), issue.GetProperty("requests").GetInt64()));
        Assert.Equal("healthy", data[1].GetProperty("health").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, data[1].GetProperty("users_total").ValueKind);

        var many = string.Join(",", Enumerable.Range(0, 101).Select(_ => ProjectId.New().ToString()));
        foreach (var query in new[] { "", "?project_ids=", $"?project_ids={project},{project}", $"?project_ids={many}", "?project_ids=nope" })
        {
            var refused = await ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/usage/projects" + query, admin), Cancel),
                HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Equal("project_ids", refused.GetProperty("errors")[0].GetProperty("field").GetString());
        }

        // An agent reads its own project's usage, never the instance list.
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel);
        using (var own = await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/usage", token, project), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        }

        using var listed = await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/usage/projects?project_ids={project}", token), Cancel);
        Assert.Equal(HttpStatusCode.Forbidden, listed.StatusCode);
    }

    [Fact]
    public async Task A_function_call_counts_a_request_and_a_run_and_a_timeout_counts_a_failure() // covers: AC-1, AC-2
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo(201) };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Functions", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        await FlushAsync(host);

        using (var ok = await client.SendAsync(Call(HttpMethod.Post, project, "hello"), Cancel))
        {
            Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        }

        executor.InvokeBehavior = _ => Task.FromResult(new SandboxInvocationResult(SandboxOutcome.Timeout, null, null, null, 15_000, false, "sbx_fake"));
        using (var timedOut = await client.SendAsync(Call(HttpMethod.Post, project, "hello"), Cancel))
        {
            Assert.NotEqual(HttpStatusCode.Created, timedOut.StatusCode);
        }

        await FlushAsync(host);
        var usage = await UsageAsync(client, admin, project);
        Assert.Equal(2L, usage.GetProperty("requests").GetInt64());
        Assert.Equal((2L, 1L), (usage.GetProperty("function_runs").GetInt64(), usage.GetProperty("function_failures").GetInt64()));
    }

    [Fact]
    public async Task The_trim_deletes_hours_past_the_retention() // covers: AC-9
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Trimmed", Cancel);
        await ExecuteAsync(owner,
            """
            INSERT INTO usage.hours (project_id, hour, requests)
            VALUES ($1, date_trunc('hour', now()) - interval '31 days', 5), ($1, date_trunc('hour', now()) - interval '29 days', 7)
            """, Cancel, Id(project).Value);

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
            await using var connection = await scope.ServiceProvider.GetRequiredService<Npgsql.NpgsqlDataSource>().OpenConnectionAsync(Cancel);
            await using var transaction = await connection.BeginTransactionAsync(Cancel);
            await queue.EnqueueAsync(connection, transaction, UsageJobs.Trim, NoPayload.Value, null, Cancel);
            await transaction.CommitAsync(Cancel);
        }

        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(7L, await ScalarAsync<long>(owner, "SELECT sum(requests)::bigint FROM usage.hours WHERE project_id = $1", Cancel, Id(project).Value));
    }
}
