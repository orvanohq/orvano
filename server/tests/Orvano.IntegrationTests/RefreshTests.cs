using System.Net;
using System.Text.Json;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Auth.UserSessions;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Refresh rotation, the reuse grace, reuse detection and the session limits (spec 0016, AC-8 to AC-10, AC-19).</summary>
public sealed class RefreshTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_previous_token_inside_the_grace_returns_the_same_new_token_and_after_it_ends_the_session()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);

        var first = await RefreshAsync(client, project, user.RefreshToken);
        var next = first.GetProperty("refresh_token").GetString()!;

        clock.Advance(TimeSpan.FromSeconds(9));
        var again = await RefreshAsync(client, project, user.RefreshToken);
        Assert.Equal(next, again.GetProperty("refresh_token").GetString());
        Assert.Equal(Sha256(next), await ScalarAsync<byte[]>(owner, "SELECT refresh_token_hash FROM auth.user_sessions", Cancel));
        var graceAccess = again.GetProperty("access_token").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", graceAccess, project), Cancel)).StatusCode);

        clock.Advance(TimeSpan.FromSeconds(2));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, user.RefreshToken), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_reused");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
        Assert.Equal([user.SessionId], await ColumnAsync(owner, "SELECT payload->>'session_id' FROM core.outbox_events WHERE type = 'user_session.ended' AND payload->>'reason' = 'refresh_token_reused'", Cancel));
        Assert.Equal(["user"], await ColumnAsync(owner, "SELECT actor_type FROM core.audit_events WHERE action = 'user_session.ended'", Cancel));
        Assert.Contains(host.Logs.Entries, e => e.Message.Contains(user.SessionId, StringComparison.Ordinal) && e.Level == Microsoft.Extensions.Logging.LogLevel.Warning);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, next), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", graceAccess, project), Cancel), HttpStatusCode.Unauthorized, "auth.session_ended");
    }

    [Fact]
    public async Task Ten_refreshes_at_once_with_one_token_all_get_the_same_new_token()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);

        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => RefreshAsync(client, project, user.RefreshToken)));

        var tokens = answers.Select(a => a.GetProperty("refresh_token").GetString()).Distinct().ToList();
        Assert.Single(tokens);
        Assert.Equal(Sha256(tokens[0]!), await ScalarAsync<byte[]>(owner, "SELECT refresh_token_hash FROM auth.user_sessions", Cancel));
    }

    [Fact]
    public async Task A_token_two_rotations_old_is_merely_refused_and_another_projects_header_or_a_bad_token_is_invalid()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (other, _) = await client.ProjectWithKeyAsync(admin, Cancel, "Other");
        var user = await client.SignedInUserAsync(key, project, Cancel);

        var second = (await RefreshAsync(client, project, user.RefreshToken)).GetProperty("refresh_token").GetString()!;
        clock.Advance(TimeSpan.FromMinutes(1));
        var third = (await RefreshAsync(client, project, second)).GetProperty("refresh_token").GetString()!;

        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, user.RefreshToken), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_invalid");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));

        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(other, third), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, "orr_" + new string('0', 48)), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, "not a token"), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(Wire.Ids.ProjectId.New().ToString(), third), Cancel), HttpStatusCode.NotFound, "project.not_found");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Refresh(project, third), Cancel)).StatusCode);
    }

    [Fact]
    public async Task With_no_grace_the_previous_token_ends_the_session_at_once()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel, new Dictionary<string, string> { ["Auth:UserSessions:RefreshReuseGrace"] = "00:00:00" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);

        await RefreshAsync(client, project, user.RefreshToken);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, user.RefreshToken), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_reused");
    }

    [Fact]
    public async Task A_dry_run_checks_the_token_and_writes_nothing_and_the_idempotency_key_is_ignored()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);

        var dry = Refresh(project, user.RefreshToken);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var answer = await AuthTestSupport.JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Contains("null", answer.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("orr_", answer.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(Sha256(user.RefreshToken), await ScalarAsync<byte[]>(owner, "SELECT refresh_token_hash FROM auth.user_sessions", Cancel));

        var dryBad = Refresh(project, "orr_" + new string('1', 48));
        dryBad.Headers.Add("Orvano-Dry-Run", "true");
        await ApiTestHost.ProblemAsync(await client.SendAsync(dryBad, Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_invalid");

        // The same Idempotency-Key on two refreshes: each runs, nothing is replayed or stored.
        var idempotency = Guid.NewGuid().ToString();
        var one = Refresh(project, user.RefreshToken);
        one.Headers.Add("Idempotency-Key", idempotency);
        var second = (await AuthTestSupport.JsonAsync(await client.SendAsync(one, Cancel), HttpStatusCode.OK, Cancel)).GetProperty("refresh_token").GetString()!;
        var two = Refresh(project, second);
        two.Headers.Add("Idempotency-Key", idempotency);
        var third = (await AuthTestSupport.JsonAsync(await client.SendAsync(two, Cancel), HttpStatusCode.OK, Cancel)).GetProperty("refresh_token").GetString()!;
        Assert.NotEqual(second, third);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.idempotency_keys WHERE key = $1", Cancel, idempotency));
    }

    [Fact]
    public async Task A_session_idle_for_30_days_or_a_year_old_however_often_it_refreshed_ends()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var idle = await client.SignedInUserAsync(key, project, Cancel);
        var busy = await client.SignedInUserAsync(key, project, Cancel);

        // The busy session refreshes every 29 days; the idle one never does.
        var token = busy.RefreshToken;
        for (var day = 29; day <= 29 * 12; day += 29)
        {
            clock.Advance(TimeSpan.FromDays(29));
            if (day == 29 + 29)
            {
                await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, idle.RefreshToken), Cancel), HttpStatusCode.Unauthorized, "auth.session_ended");
            }

            token = (await RefreshAsync(client, project, token)).GetProperty("refresh_token").GetString()!;
        }

        // 348 days in; one more 29 day step passes the year.
        clock.Advance(TimeSpan.FromDays(18));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, token), Cancel), HttpStatusCode.Unauthorized, "auth.session_ended");
    }

    [Fact]
    public async Task The_trim_deletes_only_sessions_past_a_limit_and_writes_no_event()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var stale = await client.SignedInUserAsync(key, project, Cancel);
        var fresh = await client.SignedInUserAsync(key, project, Cancel);

        clock.Advance(TimeSpan.FromDays(20));
        await RefreshAsync(client, project, fresh.RefreshToken);
        clock.Advance(TimeSpan.FromDays(11));
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        await host.EnqueueJobAsync(UserSessionJobs.TrimUserSessions, NoPayload.Value, Cancel);
        for (var i = 0; i < 3; i++)
        {
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        Assert.Equal([fresh.SessionId], await ColumnAsync(owner, "SELECT core.typeid('uss', id) FROM auth.user_sessions", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
        Assert.NotEqual(stale.SessionId, fresh.SessionId);
    }

    private static async Task<JsonElement> RefreshAsync(HttpClient client, string project, string token) =>
        await AuthTestSupport.JsonAsync(await client.SendAsync(Refresh(project, token), Cancel), HttpStatusCode.OK, Cancel);
}
