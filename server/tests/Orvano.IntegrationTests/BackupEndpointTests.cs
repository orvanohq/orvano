using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// The instance backup endpoints (spec 0092, AC-9) and the <c>database</c> setup check (AC-19): Back up now queues one
/// run, refuses a second while it is open, the job runs it, and status, list, get and the setup check report it.
/// </summary>
public sealed class BackupEndpointTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-6, AC-9, AC-19
    [Fact]
    public async Task Back_up_now_queues_one_run_that_the_job_runs_and_every_read_reports()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Setup:Checks:MinIntervalSeconds"] = "1" });
        await using var hostScope = host;
        using var client = host.CreateClient();

        var before = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/backups/status", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(before.GetProperty("enabled").GetBoolean());
        Assert.Equal("local", before.GetProperty("target").GetString());
        Assert.Equal("0 2 * * *", before.GetProperty("schedule").GetString());
        Assert.Equal(7, before.GetProperty("retention_days").GetInt32());
        Assert.Equal(JsonValueKind.String, before.GetProperty("next_run_at").ValueKind);
        Assert.Equal(JsonValueKind.Null, before.GetProperty("last_succeeded").ValueKind);
        Assert.Equal(("passed", "backup_pending"), await DatabaseCheckAsync(client, admin));
        // That check started before this point, so once the stopwatch passes Setup:Checks:MinIntervalSeconds (1 s here)
        // the next max_age=0 read runs the check again instead of answering this run (spec 0091).
        var sinceFirstCheck = Stopwatch.StartNew();

        using var created = await client.SendAsync(Request(HttpMethod.Post, "/v1/backups", admin), Cancel);
        var queued = await JsonAsync(created, HttpStatusCode.Created, Cancel);
        var id = queued.GetProperty("id").GetString()!;
        Assert.True(BackupId.TryParse(id, null, out _));
        Assert.Equal($"/v1/backups/{id}", created.Headers.Location?.OriginalString);
        Assert.Equal(("manual", "queued"), (queued.GetProperty("kind").GetString(), queued.GetProperty("status").GetString()));
        Assert.Equal("account", queued.GetProperty("requested_by").GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Null, queued.GetProperty("restore_command").ValueKind);

        // A second request while the first is open is refused.
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Post, "/v1/backups", admin), Cancel), HttpStatusCode.Conflict, "backup.in_progress");
        var running = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/backups/status", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(id, running.GetProperty("running").GetProperty("id").GetString());

        await host.Jobs().RunJobsOnceAsync(Cancel);

        var done = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, $"/v1/backups/{id}", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("succeeded", done.GetProperty("status").GetString());
        Assert.Equal($"sudo orvano server restore --backup {id}", done.GetProperty("restore_command").GetString());
        Assert.True(done.GetProperty("total_bytes").GetInt64() > 0);
        Assert.Equal(JsonValueKind.String, done.GetProperty("expires_at").ValueKind);

        var list = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/backups?limit=1", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal([id], list.GetProperty("data").EnumerateArray().Select(b => b.GetProperty("id").GetString()));

        var after = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/backups/status", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(JsonValueKind.Null, after.GetProperty("running").ValueKind);
        Assert.Equal(id, after.GetProperty("last_succeeded").GetProperty("id").GetString());
        var interval = TimeSpan.FromSeconds(1.1);
        if (sinceFirstCheck.Elapsed < interval)
        {
            await Task.Delay(interval - sinceFirstCheck.Elapsed, Cancel);
        }

        Assert.Equal(("passed", "backup_ok"), await DatabaseCheckAsync(client, admin));

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, $"/v1/backups/{BackupId.New()}", admin), Cancel), HttpStatusCode.NotFound, "backup.not_found");
    }

    // covers: AC-9, AC-19
    [Fact]
    public async Task With_backups_off_back_up_now_is_refused_and_the_check_says_so()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Backups:Enabled"] = "false" });
        await using var hostScope = host;
        using var client = host.CreateClient();

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Post, "/v1/backups", admin), Cancel), HttpStatusCode.Conflict, "backup.disabled");
        var status = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/backups/status", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(status.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("next_run_at").ValueKind);
        Assert.Equal(("attention", "backups_off"), await DatabaseCheckAsync(client, admin));
    }

    private static async Task<(string Status, string Reason)> DatabaseCheckAsync(HttpClient client, TestSession admin)
    {
        var report = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/setup/checks?max_age=0", admin), Cancel), HttpStatusCode.OK, Cancel);
        var check = report.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "database");
        return (check.GetProperty("status").GetString()!, check.GetProperty("reason").GetString()!);
    }
}
