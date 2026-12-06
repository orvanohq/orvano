using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Auth.Passwords;
using Orvano.Modules.Auth.UserSessions;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The end user failure lock, the trim and the project delete of its rows (spec 0018, AC-7, AC-18).</summary>
public sealed class UserSignInThrottleTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Email = "ada@example.com";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Five_failures_lock_the_email_in_the_project_for_one_window_from_the_fifth_without_hashing()
    {
        using var hasher = new TestHasher();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartAsync(hasher, clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (other, _) = await client.ProjectWithKeyAsync(admin, Cancel, "Other");
        await client.SignUpAsync(project, Email, Cancel);
        await client.SignUpAsync(other, Email, Cancel);

        for (var i = 0; i < 5; i++)
        {
            await ApiTestHost.ProblemAsync(await SignInAsync(client, project, Email, $"wrong password {i}"), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
            clock.Advance(TimeSpan.FromSeconds(10));
        }

        Assert.Contains(host.Logs.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("the email is locked", StringComparison.Ordinal));
        var verifies = hasher.Verifies;
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        using (var locked = await SignInAsync(client, project, " ADA@example.com", UserPassword))
        {
            await ApiTestHost.ProblemAsync(locked, HttpStatusCode.TooManyRequests, "auth.sign_in_throttled");
            Assert.Equal("890", locked.Headers.GetValues("Retry-After").Single());
        }

        Assert.Equal(verifies, hasher.Verifies);
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));

        // The same email in another project, and another email in this one, are not affected.
        await client.SignInWithPasswordAsync(other, Email, Cancel);
        await ApiTestHost.ProblemAsync(await SignInAsync(client, project, "grace@example.com", UserPassword), HttpStatusCode.Unauthorized, "auth.invalid_credentials");

        // The lock ends 15 minutes after the 5th attempt, which was 10 seconds ago; the success clears the count.
        clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(11));
        await ApiTestHost.ProblemAsync(await SignInAsync(client, project, Email, UserPassword), HttpStatusCode.TooManyRequests, "auth.sign_in_throttled");
        clock.Advance(TimeSpan.FromSeconds(2));
        await client.SignInWithPasswordAsync(project, Email, Cancel);
        Assert.Equal(["grace@example.com"], await ColumnAsync(owner, "SELECT email_key FROM auth.user_sign_in_failures WHERE core.typeid('prj', project_id) = $1", Cancel, project));
    }

    [Fact]
    public async Task Twenty_parallel_wrong_attempts_let_at_most_five_reach_the_hasher()
    {
        using var hasher = new TestHasher();
        var (host, _, admin) = await StartAsync(hasher);
        await using var _h = host;
        using var setup = host.Client();
        var (project, _) = await setup.ProjectWithKeyAsync(admin, Cancel);
        await setup.SignUpAsync(project, Email, Cancel);
        var before = hasher.Verifies;

        var statuses = await Task.WhenAll(Enumerable.Range(0, 20).Select(async i =>
        {
            using var client = host.Client();
            using var response = await SignInAsync(client, project, Email, $"wrong password {i}");
            return response.StatusCode;
        }));

        Assert.True(hasher.Verifies - before <= 5, $"{hasher.Verifies - before} attempts reached the hasher.");
        Assert.Equal(5, statuses.Count(s => s == HttpStatusCode.Unauthorized));
        Assert.Equal(15, statuses.Count(s => s == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task Dry_run_failures_count_and_a_success_clears_the_count()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        await client.SignUpAsync(project, Email, Cancel);

        for (var i = 0; i < 4; i++)
        {
            var request = Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = Email, password = $"wrong password {i}" });
            request.Headers.Add("Orvano-Dry-Run", "true");
            await ApiTestHost.ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        }

        Assert.Equal(4, await ScalarAsync<int>(owner, "SELECT failures FROM auth.user_sign_in_failures", Cancel));
        await client.SignInWithPasswordAsync(project, Email, Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sign_in_failures", Cancel));
    }

    [Fact]
    public async Task A_lock_survives_a_restart()
    {
        var masterKey = OrvanoAppFactory.NewMasterKey();
        var settings = new Dictionary<string, string> { ["Secrets:MasterKey"] = masterKey };
        string owner, project;
        var (first, firstOwner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, settings);
        await using (first)
        {
            owner = firstOwner;
            using var client = first.Client();
            (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
            await client.SignUpAsync(project, Email, Cancel);
            for (var i = 0; i < 5; i++)
            {
                using var _ = await SignInAsync(client, project, Email, $"wrong password {i}");
            }
        }

        await using var second = await PipelineTestHost.Create(owner, settings: Settings(settings), consumers: false).StartAsync(Cancel);
        using var again = second.Client();
        await ApiTestHost.ProblemAsync(await SignInAsync(again, project, Email, UserPassword), HttpStatusCode.TooManyRequests, "auth.sign_in_throttled");
    }

    [Fact]
    public async Task The_trim_deletes_only_counts_whose_window_ended_a_day_ago_and_hold_no_lock_and_writes_no_event()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartAsync(clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        // An old count, then a lock whose window started long ago but is set to end later, then a fresh count.
        using (var _ = await SignInAsync(client, project, "old@example.com", UserPassword))
        {
        }

        for (var i = 0; i < 5; i++)
        {
            using var _ = await SignInAsync(client, project, "locked@example.com", UserPassword);
        }

        clock.Advance(TimeSpan.FromDays(2));
        await ExecuteAsync(owner, "UPDATE auth.user_sign_in_failures SET locked_until = $1 WHERE email_key = 'locked@example.com'", Cancel, clock.GetUtcNow().AddMinutes(5));
        using (var _ = await SignInAsync(client, project, "fresh@example.com", UserPassword))
        {
        }

        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        await host.EnqueueJobAsync(UserSessionJobs.TrimUserSessions, NoPayload.Value, Cancel);
        for (var i = 0; i < 3; i++)
        {
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        Assert.Equal(["fresh@example.com", "locked@example.com"], await ColumnAsync(owner, "SELECT email_key FROM auth.user_sign_in_failures ORDER BY email_key", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
    }

    [Fact]
    public async Task Deleting_a_project_removes_its_failure_counts_and_email_tokens()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (other, _) = await client.ProjectWithKeyAsync(admin, Cancel, "Other");
        foreach (var id in new[] { project, other })
        {
            var user = UserOf(await client.SignUpAsync(id, Email, Cancel));
            using var _ = await SignInAsync(client, id, Email, "wrong password here");
            await ExecuteAsync(owner, """
                INSERT INTO auth.email_tokens (user_id, kind, project_id, token_hash, email_normalized, created_at, expires_at)
                SELECT id, 'verification', project_id, $2, email_normalized, now(), now() + interval '1 day' FROM auth.users WHERE core.typeid('usr', id) = $1
                """, Cancel, user.UserId, Sha256(id));
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);
        for (var i = 0; i < 4; i++)
        {
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        foreach (var table in new[] { "auth.user_sign_in_failures", "auth.email_tokens" })
        {
            Assert.Equal([other], await ColumnAsync(owner, $"SELECT core.typeid('prj', project_id) FROM {table}", Cancel));
        }
    }

    private static Task<HttpResponseMessage> SignInAsync(HttpClient client, string project, string email, string password) =>
        client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password }), Cancel);

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(TestHasher? hasher = null, ManualClock? clock = null) =>
        ProjectTestSupport.StartAsync(postgres, Cancel, null, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            if (hasher is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<IPasswordHasher>(hasher));
            }

            if (clock is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            }
        });
}
