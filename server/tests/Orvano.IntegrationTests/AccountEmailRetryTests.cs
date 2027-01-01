using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Modules.Email.AccountEmails;
using Orvano.Modules.Email.AuthEmails;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Failures, retries, expiry and the final states of an account email, on a manual clock (spec 0024, AC-7, after spec 0017's AC-14).</summary>
public sealed class AccountEmailRetryTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private const string MemberPassword = "another horse battery staple";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static ManualClock Clock() => new(DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

    /// <summary>A host on a manual clock with a developer whose email is new (joined before any SMTP settings, so no invite email is queued).</summary>
    private async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin, HttpClient Client, string Email, TestSession Member, ManualClock Clock)> StartAsync(
        IReadOnlyDictionary<string, string>? more = null)
    {
        var clock = Clock();
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, more,
            services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        var email = $"a{Guid.NewGuid():N}@retry.example.com";
        var (_, member) = await host.JoinAsync(admin, "developer", Cancel, email);
        return (host, owner, admin, host.Client(), email, member, clock);
    }

    private static object ClosedSettings() =>
        new { host = "127.0.0.1", port = ClosedPort(), security = "none", from_address = "auth@orvano.example.com" };

    private static async Task<JsonElement> OnlyRowAsync(HttpClient client, TestSession admin)
    {
        var page = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/email/account_messages", admin), Cancel), HttpStatusCode.OK, Cancel);
        return Assert.Single(page.GetProperty("data").EnumerateArray().ToList());
    }

    private static async Task RecoverAsync(HttpClient client, string email) =>
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/v1/account/password/recovery", new { email }, Cancel)).StatusCode);

    [Fact]
    public async Task A_closed_port_retries_on_the_plan_and_fails_at_the_attempt_limit()
    {
        // covers: AC-7 (the retry plan and Email:Send:MaxAttempts)
        var (host, owner, admin, client, email, _, clock) = await StartAsync(new Dictionary<string, string> { ["Email:Send:MaxAttempts"] = "3" });
        await using var _h = host;
        using var _c = client;
        await client.SaveSmtpAsync(admin, ClosedSettings(), Cancel);
        await RecoverAsync(client, email);

        await host.Jobs().RunJobsOnceAsync(Cancel);
        var row = await OnlyRowAsync(client, admin);
        Assert.Equal("password_reset", row.GetProperty("kind").GetString());
        Assert.Equal("queued", row.GetProperty("status").GetString());
        Assert.Equal(1, row.GetProperty("attempts").GetInt32());
        Assert.StartsWith("Could not connect to 127.0.0.1:", row.GetProperty("error").GetString(), StringComparison.Ordinal);

        // Not due before 15 seconds.
        clock.Advance(TimeSpan.FromSeconds(14));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(1, (await OnlyRowAsync(client, admin)).GetProperty("attempts").GetInt32());

        clock.Advance(TimeSpan.FromSeconds(1));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(2, (await OnlyRowAsync(client, admin)).GetProperty("attempts").GetInt32());

        clock.Advance(TimeSpan.FromMinutes(1));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        row = await OnlyRowAsync(client, admin);
        Assert.Equal("failed", row.GetProperty("status").GetString());
        Assert.Equal(3, row.GetProperty("attempts").GetInt32());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("sent_at").ValueKind);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_account' AND state <> 'done'", Cancel));
    }

    [Fact]
    public async Task A_delayed_email_says_the_time_its_link_has_left()
    {
        // covers: AC-11 (the time in words, counted from when the email goes out)
        var (host, _, admin, client, email, _, clock) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SaveSmtpAsync(admin, ClosedSettings(), Cancel);
        await RecoverAsync(client, email);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        clock.Advance(TimeSpan.FromMinutes(20));
        await host.Jobs().RunJobsOnceAsync(Cancel);

        var text = (await mailpit.Mailpit.Client.SingleToAsync(email, Cancel)).GetProperty("Text").GetString();
        Assert.Contains("expires in 40 minutes", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_expiry_ends_retries_and_keeps_the_last_error()
    {
        // covers: AC-7 (expires_at passing)
        var (host, _, admin, client, email, _, clock) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SaveSmtpAsync(admin, ClosedSettings(), Cancel);
        await RecoverAsync(client, email);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal("queued", (await OnlyRowAsync(client, admin)).GetProperty("status").GetString());

        // The reset link lives 60 minutes; the next run after that gives up without a send.
        clock.Advance(TimeSpan.FromMinutes(61));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        var row = await OnlyRowAsync(client, admin);
        Assert.Equal("failed", row.GetProperty("status").GetString());
        Assert.Equal(1, row.GetProperty("attempts").GetInt32());
        var error = row.GetProperty("error").GetString()!;
        Assert.StartsWith(SendAuthEmailJob.Expired, error, StringComparison.Ordinal);
        Assert.Contains("Could not connect", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Settings_removed_before_the_job_runs_fail_it_without_a_send()
    {
        // covers: AC-7 (no settings)
        var (host, _, admin, client, _, _, _) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        var to = $"nosmtp-{Guid.NewGuid():N}@invited.example.com";
        await JsonAsync(await client.SendAsync(Request(HttpMethod.Post, "/v1/invitations", admin, new { email = to, role = "viewer" }), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, "/v1/email/smtp", admin), Cancel)).StatusCode);

        await host.Jobs().RunJobsOnceAsync(Cancel);

        var row = await OnlyRowAsync(client, admin);
        Assert.Equal("failed", row.GetProperty("status").GetString());
        Assert.Equal(0, row.GetProperty("attempts").GetInt32());
        Assert.Equal(SendAuthEmailJob.NotConfigured, row.GetProperty("error").GetString());
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(to, Cancel));
    }

    [Fact]
    public async Task A_reset_cleared_by_a_password_change_before_the_job_runs_is_never_sent()
    {
        // covers: AC-7 (the reset was cleared, so its link is not current)
        var (host, _, admin, client, email, member, _) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        await RecoverAsync(client, email);
        await JsonAsync(await client.SendAsync(Request(HttpMethod.Patch, "/v1/account", member, new { current_password = MemberPassword, new_password = "quiet harbor compass 17" }), Cancel),
            HttpStatusCode.OK, Cancel);

        await host.Jobs().RunJobsOnceAsync(Cancel);

        var row = await OnlyRowAsync(client, admin);
        Assert.Equal("failed", row.GetProperty("status").GetString());
        Assert.Equal(SendAccountEmailJob.NotCurrent, row.GetProperty("error").GetString());
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(email, Cancel));
    }

    [Fact]
    public async Task The_queues_last_try_marks_the_row_failed()
    {
        // covers: AC-7 (the job's last try)
        var (host, owner, admin, client, email, _, _) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SaveSmtpAsync(admin, ClosedSettings(), Cancel);
        await RecoverAsync(client, email);
        await ExecuteAsync(owner, "UPDATE core.jobs SET attempts = 99 WHERE kind = 'email.send_account'", Cancel);

        await host.Jobs().RunJobsOnceAsync(Cancel);

        var row = await OnlyRowAsync(client, admin);
        Assert.Equal("failed", row.GetProperty("status").GetString());
        Assert.Equal(1, row.GetProperty("attempts").GetInt32());
    }

    [Fact]
    public async Task A_sent_email_is_not_sent_again_when_its_job_runs_twice()
    {
        // covers: AC-7 (a job that runs after its row is final sends nothing)
        var (host, owner, admin, client, _, _, _) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        var to = $"once-{Guid.NewGuid():N}@invited.example.com";
        await JsonAsync(await client.SendAsync(Request(HttpMethod.Post, "/v1/invitations", admin, new { email = to, role = "viewer" }), Cancel), HttpStatusCode.Created, Cancel);
        var payload = JsonSerializer.Deserialize(
            (await ScalarAsync<string>(owner, "SELECT payload::text FROM core.jobs WHERE kind = 'email.send_account'", Cancel))!,
            EmailJsonContext.Default.SendAccountEmailPayload)!;

        await host.Jobs().RunJobsOnceAsync(Cancel);
        await mailpit.Mailpit.Client.SingleToAsync(to, Cancel);
        await host.EnqueueJobAsync(EmailJobs.SendAccount, payload, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(1, await mailpit.Mailpit.Client.CountToAsync(to, Cancel));
        var row = await OnlyRowAsync(client, admin);
        Assert.Equal("sent", row.GetProperty("status").GetString());
        Assert.Equal(1, row.GetProperty("attempts").GetInt32());
    }
}
