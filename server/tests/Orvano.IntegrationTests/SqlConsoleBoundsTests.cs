using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.SqlTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The SQL console's bounds (spec 0039): the timeout and its escapes, lock waits, the slots, a caller who leaves, the
/// size cap, the audit row's limits and failure, and what the logs and the meter see (AC-11, AC-13, AC-18, AC-19).
/// </summary>
public sealed class SqlConsoleBoundsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string> OneSecond = new() { ["Database:Sql:StatementTimeout"] = "00:00:01" };

    [Theory]
    [InlineData("SELECT pg_sleep(30)")]
    [InlineData("SELECT set_config('statement_timeout', '0', true), pg_sleep(30)")]
    [InlineData("SELECT count(*) FROM generate_series(1, 1000000000)")]
    public async Task A_query_past_the_timeout_is_stopped_even_when_it_turns_the_timeout_off(string sql) // covers: AC-11
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel, OneSecond);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);

        var clock = Stopwatch.StartNew();
        var problem = await client.SqlProblemAsync(admin, project, sql, HttpStatusCode.UnprocessableEntity, "db.sql_timeout");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"took {clock.Elapsed}");
        Assert.Equal("57014", Assert.Single(problem.GetProperty("errors").EnumerateArray()).GetProperty("code").GetString());

        var audit = Assert.Single(await SqlAuditsAsync(owner, project));
        Assert.Equal("timeout", audit.GetProperty("outcome").GetString());
        Assert.Equal("57014", audit.GetProperty("sqlstate").GetString());
        Assert.Equal(0L, await SqlBackendsAsync(postgres.SuperuserFor(owner), project));
    }

    [Fact]
    public async Task A_lock_wait_past_three_seconds_is_a_timeout_and_nothing_a_session_sets_outlives_its_run() // covers: AC-11
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "a");
        var superuser = postgres.SuperuserFor(owner);

        await using (var holder = new NpgsqlConnection(superuser))
        {
            await holder.OpenAsync(Cancel);
            await using var transaction = await holder.BeginTransactionAsync(Cancel);
            await using (var lockTable = new NpgsqlCommand($"LOCK TABLE \"{project}\".notes IN ACCESS EXCLUSIVE MODE", holder, transaction))
            {
                await lockTable.ExecuteNonQueryAsync(Cancel);
            }

            var clock = Stopwatch.StartNew();
            var problem = await client.SqlProblemAsync(admin, project, "SELECT * FROM notes", HttpStatusCode.UnprocessableEntity, "db.sql_timeout");
            Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(6));
            Assert.Equal("55P03", Assert.Single(problem.GetProperty("errors").EnumerateArray()).GetProperty("code").GetString());
        }

        // A lock for the session is refused (spec 0101, AC-2), so a setting for the session shows that the next run
        // starts on a connection of its own.
        await client.SqlProblemAsync(admin, project, "SELECT pg_try_advisory_lock(424242)", HttpStatusCode.UnprocessableEntity, "db.sql_failed");
        Assert.Equal([["left"]], RowsOf(await client.RunSqlAsync(admin, project, "SELECT set_config('orvano_test.mark', 'left', false)")));
        Assert.NotEqual([["left"]], RowsOf(await client.RunSqlAsync(admin, project, "SELECT coalesce(current_setting('orvano_test.mark', true), '')")));
        Assert.Equal(0L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND objid = 424242", Cancel));
    }

    [Fact]
    public async Task One_run_past_the_process_slots_is_busy_at_once_without_an_audit_row() // covers: AC-13
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Database:Sql:MaxConcurrent"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);
        var other = await client.NotesWithRowsAsync(admin);

        var slow = client.RunSqlAsync(admin, project, "SELECT pg_sleep(3)");
        await WaitForBackendsAsync(postgres.SuperuserFor(owner), project, 1);

        var clock = Stopwatch.StartNew();
        var response = await client.SendAsync(Sql(admin, other, "SELECT 1"), Cancel);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1));
        Assert.Equal("1", Assert.Single(response.Headers.GetValues("Retry-After")));
        await ApiTestHost.ProblemAsync(response, HttpStatusCode.TooManyRequests, "db.sql_busy");

        await slow;
        Assert.Equal([["1"]], RowsOf(await client.RunSqlAsync(admin, other, "SELECT 1")));
        Assert.Single(await SqlAuditsAsync(owner, other));
    }

    [Fact]
    public async Task A_project_holds_two_slots_and_the_role_limit_answers_busy_too() // covers: AC-13
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);
        var other = await client.NotesWithRowsAsync(admin);
        var superuser = postgres.SuperuserFor(owner);

        var slow = new[] { client.RunSqlAsync(admin, project, "SELECT pg_sleep(3)"), client.RunSqlAsync(admin, project, "SELECT pg_sleep(3)") };
        await WaitForBackendsAsync(superuser, project, 2);
        await client.SqlProblemAsync(admin, project, "SELECT 1", HttpStatusCode.TooManyRequests, "db.sql_busy");
        Assert.Equal([["1"]], RowsOf(await client.RunSqlAsync(admin, other, "SELECT 1")));
        await Task.WhenAll(slow);

        // Postgres refusing the connection (53300) is busy as well.
        await ExecuteAsync(superuser, $"ALTER ROLE \"{other}_sql\" CONNECTION LIMIT 0", Cancel);
        await client.SqlProblemAsync(admin, other, "SELECT 1", HttpStatusCode.TooManyRequests, "db.sql_busy");
        Assert.Equal(2, (await SqlAuditsAsync(owner, project)).Count);
        Assert.Single(await SqlAuditsAsync(owner, other));
    }

    [Fact]
    public async Task A_caller_who_leaves_cancels_the_query_and_the_audit_row_says_so() // covers: AC-11, AC-18
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);
        var superuser = postgres.SuperuserFor(owner);

        using var leave = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        // The in memory test server may turn the abort into a 499 answer where a real socket would show nothing.
        var run = client.SendAsync(ContractCheck.Skip(Sql(admin, project, "SELECT pg_sleep(8)")), leave.Token);
        await WaitForBackendsAsync(superuser, project, 1);
        var clock = Stopwatch.StartNew();
        await leave.CancelAsync();
        try
        {
            using var answered = await run;
            Assert.Equal(499, (int)answered.StatusCode);
        }
        catch (OperationCanceledException)
        {
            // The usual end: the caller saw no answer.
        }

        while ((await SqlAuditsAsync(owner, project)).Count == 0 && clock.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(100, Cancel);
        }

        var audit = Assert.Single(await SqlAuditsAsync(owner, project));
        Assert.Equal("cancelled", audit.GetProperty("outcome").GetString());

        // Postgres ends a closed connection's process a moment later. pg_sleep(8) cannot end by itself this soon.
        while (await SqlBackendsAsync(superuser, project) > 0)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(6), "the query's connection is still open");
            await Task.Delay(50, Cancel);
        }
    }

    [Fact]
    public async Task A_caller_who_leaves_while_the_login_opens_leaves_no_connection_behind() // covers: AC-11, AC-13
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);
        await client.RunSqlAsync(admin, project, "SELECT 1"); // sets the login's password

        // OpenAsync reads pg_proc before it hands the connection out, so a lock on pg_proc holds it there.
        await using var holder = new NpgsqlConnection(postgres.SuperuserFor(owner));
        await holder.OpenAsync(Cancel);
        await using var transaction = await holder.BeginTransactionAsync(Cancel);
        await ExecAsync(holder, "LOCK TABLE pg_catalog.pg_proc IN ACCESS EXCLUSIVE MODE");
        var login = host.Services.GetRequiredService<ProjectSqlLogin>();
        var id = ProjectId.Parse(project, null);

        // A connection nobody closed ends too, once it is garbage collected, so only one that ends at once counts. A busy
        // machine may be slow to end a closed one: one of three is enough.
        var closedAtOnce = false;
        for (var attempt = 0; attempt < 3 && !closedAtOnce; attempt++)
        {
            // The try before this one may still be on its way out, and would count as a second wait.
            await WaitUntilAsync(async () => await CountAsync(holder, project, "true") == 0, TimeSpan.FromSeconds(15), "the connection of the try before stayed open");
            using var leave = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
            var opening = login.OpenAsync(id, DatabaseId.DefaultOf(id), TimeSpan.FromSeconds(30), leave.Token);
            await WaitUntilAsync(async () => opening.IsCompleted || await CountAsync(holder, project, "wait_event_type = 'Lock'") == 1, TimeSpan.FromSeconds(15), "the open never reached its check");
            await leave.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);

            // One quiet wait: polling allocates, and the collection it brings on would close a forgotten connection.
            await Task.Delay(200, Cancel);
            closedAtOnce = await CountAsync(holder, project, "true") == 0;
        }

        Assert.True(closedAtOnce, "the login's connection stayed open after its caller left");
    }

    [Fact]
    public async Task The_size_cap_stops_reading_rows_and_says_truncated() // covers: AC-8
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Database:Sql:MaxResultBytes"] = "65536" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);

        var result = await client.RunSqlAsync(admin, project, "SELECT repeat('x', 1000) FROM generate_series(1, 1000)", maxRows: 1000);
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.InRange(result.GetProperty("row_count").GetInt32(), 50, 70);
        Assert.False(result.GetProperty("values_truncated").GetBoolean());
    }

    [Fact]
    public async Task The_audit_row_keeps_two_thousand_code_points_and_a_failed_write_returns_no_rows() // covers: AC-18
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "secret");

        var sql = "SELECT 1 -- " + string.Concat(Enumerable.Repeat("😀", 2500));
        await client.RunSqlAsync(admin, project, sql);
        var audit = Assert.Single(await SqlAuditsAsync(owner, project));
        Assert.True(audit.GetProperty("sql_truncated").GetBoolean());
        var kept = audit.GetProperty("sql").GetString()!;
        Assert.Equal(2000, kept.EnumerateRunes().Count());
        Assert.StartsWith(kept, sql, StringComparison.Ordinal);

        // Fail closed: no audit row, no rows.
        var app = host.Services.GetRequiredService<DatabaseLogins>().AppUser;
        var superuser = postgres.SuperuserFor(owner);
        await ExecuteAsync(superuser, $"REVOKE INSERT ON core.audit_events FROM \"{app}\"", Cancel);
        try
        {
            var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(Sql(admin, project, "SELECT title FROM notes"), Cancel), HttpStatusCode.InternalServerError, "internal.error");
            Assert.DoesNotContain("secret", problem.GetRawText(), StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsync(superuser, $"GRANT INSERT ON core.audit_events TO \"{app}\"", Cancel);
        }
    }

    [Fact]
    public async Task Logs_never_hold_the_text_and_the_meter_counts_each_outcome() // covers: AC-19
    {
        var measured = new ConcurrentBag<(string Name, string? Outcome)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "Orvano.Database" && instrument.Name.StartsWith("orvano.db.sql.", StringComparison.Ordinal))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) => measured.Add((instrument.Name, OutcomeOf(tags))));
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => measured.Add((instrument.Name, OutcomeOf(tags))));
        listener.Start();

        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);

        await client.RunSqlAsync(admin, project, "SELECT 'marker-ok-7f3a'");
        await client.SqlProblemAsync(admin, project, "SELECT nope_marker_9c1b", HttpStatusCode.UnprocessableEntity, "db.sql_failed");

        Assert.DoesNotContain("marker-ok-7f3a", host.Logs.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain("nope_marker_9c1b", host.Logs.AllText, StringComparison.Ordinal);
        Assert.Contains(host.Logs.Entries, e => e.Message.Contains(project, StringComparison.Ordinal) && e.Message.Contains("ok", StringComparison.Ordinal));
        Assert.Contains(measured, m => m is ("orvano.db.sql.runs", "ok"));
        Assert.Contains(measured, m => m is ("orvano.db.sql.runs", "failed"));
        Assert.Contains(measured, m => m.Name == "orvano.db.sql.duration");
    }

    private static string? OutcomeOf(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        foreach (var tag in tags)
        {
            if (tag.Key == "outcome")
            {
                return tag.Value as string;
            }
        }

        return null;
    }

    private static Task<long> SqlBackendsAsync(string superuser, string project) =>
        ScalarAsync<long>(superuser, "SELECT count(*) FROM pg_stat_activity WHERE usename = $1", Cancel, $"{project}_sql");

    // Waits for the caller's pg_sleep itself, not for a statement the console sends before it.
    private static async Task WaitForBackendsAsync(string superuser, string project, int count)
    {
        var clock = Stopwatch.StartNew();
        while (await ScalarAsync<long>(superuser, "SELECT count(*) FROM pg_stat_activity WHERE usename = $1 AND wait_event = 'PgSleep'", Cancel, $"{project}_sql") < count)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"{count} console queries never started");
            await Task.Delay(50, Cancel);
        }
    }

    private static async Task<long> CountAsync(NpgsqlConnection connection, string project, string condition)
    {
        await ExecAsync(connection, "SELECT pg_stat_clear_snapshot()"); // a transaction sees one snapshot of pg_stat_activity otherwise
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM pg_stat_activity WHERE usename = $1 AND {condition}", connection);
        command.Parameters.AddWithValue($"{project}_sql");
        return (long)(await command.ExecuteScalarAsync(Cancel))!;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan within, string otherwise)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(clock.Elapsed < within, otherwise);
            await Task.Delay(50, Cancel);
        }
    }
}
