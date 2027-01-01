using System.Net;
using System.Text.Json;
using Orvano.Contracts;
using Orvano.Modules.Email.AuthEmails;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Failures, retries, expiry and the final states of an auth email, on a manual clock (spec 0017, AC-14).</summary>
public sealed class AuthEmailRetryTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static ManualClock Clock() => new(DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

    private async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin, HttpClient Client, string Project, ManualClock Clock)> StartAsync(
        IReadOnlyDictionary<string, string>? more = null)
    {
        var clock = Clock();
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, more,
            services => Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.Replace(services,
                Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton<TimeProvider>(clock)));
        var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        return (host, owner, admin, client, project, clock);
    }

    private static async Task<JsonElement> OnlyRowAsync(HttpClient client, TestSession admin, string project)
    {
        var rows = (await client.ListEmailsAsync(admin, project, Cancel)).GetProperty("data").EnumerateArray().ToList();
        return Assert.Single(rows);
    }

    private static object ClosedSettings() =>
        new { host = "127.0.0.1", port = ClosedPort(), security = "none", from_address = "auth@orvano.example.com" };

    [Fact]
    public async Task A_closed_port_retries_on_the_plan_and_fails_at_the_attempt_limit()
    {
        var (host, owner, admin, client, project, clock) = await StartAsync(new Dictionary<string, string> { ["Email:Send:MaxAttempts"] = "3" });
        await using var _h = host;
        using var _c = client;
        await client.SaveSmtpAsync(admin, ClosedSettings(), Cancel);
        await host.QueueAuthEmailAsync(LinkEmail(project, AuthEmailKind.MagicLink, "ada@users.example.com", "https://app.example.com/l", clock.GetUtcNow().AddDays(1)), Cancel);

        await host.Jobs().RunJobsOnceAsync(Cancel);
        var row = await OnlyRowAsync(client, admin, project);
        Assert.Equal("queued", row.GetProperty("status").GetString());
        Assert.Equal(1, row.GetProperty("attempts").GetInt32());
        Assert.StartsWith("Could not connect to 127.0.0.1:", row.GetProperty("error").GetString(), StringComparison.Ordinal);

        // Not due before 15 seconds.
        clock.Advance(TimeSpan.FromSeconds(14));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(1, (await OnlyRowAsync(client, admin, project)).GetProperty("attempts").GetInt32());

        clock.Advance(TimeSpan.FromSeconds(1));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(2, (await OnlyRowAsync(client, admin, project)).GetProperty("attempts").GetInt32());

        clock.Advance(TimeSpan.FromMinutes(1));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        row = await OnlyRowAsync(client, admin, project);
        Assert.Equal("failed", row.GetProperty("status").GetString());
        Assert.Equal(3, row.GetProperty("attempts").GetInt32());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("sent_at").ValueKind);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_auth' AND state <> 'done'", Cancel));
    }

    [Fact]
    public async Task The_expiry_ends_retries_and_a_run_after_it_sends_nothing()
    {
        var (host, _, admin, client, project, clock) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SaveSmtpAsync(admin, ClosedSettings(), Cancel);
        await host.QueueAuthEmailAsync(LinkEmail(project, AuthEmailKind.Verification, "ada@users.example.com", "https://app.example.com/v", clock.GetUtcNow().AddSeconds(30)), Cancel);

        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal("queued", (await OnlyRowAsync(client, admin, project)).GetProperty("status").GetString());

        // The next wait (1 minute) would pass the expiry, so the second failure is final.
        clock.Advance(TimeSpan.FromSeconds(15));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        var row = await OnlyRowAsync(client, admin, project);
        Assert.Equal("failed", row.GetProperty("status").GetString());
        Assert.Equal(2, row.GetProperty("attempts").GetInt32());
        Assert.StartsWith("Could not connect", row.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_job_that_first_runs_after_the_expiry_or_without_settings_fails_without_a_send()
    {
        var (host, _, admin, client, project, clock) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var to = $"late-{Guid.NewGuid():N}@users.example.com";
        await host.QueueAuthEmailAsync(CodeEmail(project, "nosmtp@users.example.com", "123456", clock.GetUtcNow().AddMinutes(5)), Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        var row = await OnlyRowAsync(client, admin, project);
        Assert.Equal("failed", row.GetProperty("status").GetString());
        Assert.Equal(0, row.GetProperty("attempts").GetInt32());
        Assert.Equal(SendAuthEmailJob.NotConfigured, row.GetProperty("error").GetString());

        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        await host.QueueAuthEmailAsync(CodeEmail(project, to, "123456", clock.GetUtcNow().AddMinutes(5)), Cancel);
        clock.Advance(TimeSpan.FromMinutes(6));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        var late = (await client.ListEmailsAsync(admin, project, Cancel, "?status=failed&kind=passcode")).GetProperty("data").EnumerateArray()
            .Single(r => r.GetProperty("to").GetString() == to);
        Assert.Equal(SendAuthEmailJob.Expired, late.GetProperty("error").GetString());
        Assert.Equal(0, late.GetProperty("attempts").GetInt32());
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(to, Cancel));
    }

    // covers: AC-13, a late email says how long its link still has.
    [Fact]
    public async Task A_delayed_email_says_the_time_its_link_has_left()
    {
        var (host, _, admin, client, project, clock) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SaveSmtpAsync(admin, ClosedSettings(), Cancel);
        var to = $"delayed-{Guid.NewGuid():N}@users.example.com";
        await host.QueueAuthEmailAsync(LinkEmail(project, AuthEmailKind.MagicLink, to, "https://app.example.com/l", clock.GetUtcNow().AddMinutes(15)), Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        clock.Advance(TimeSpan.FromMinutes(8));
        await host.Jobs().RunJobsOnceAsync(Cancel);

        var text = (await mailpit.Mailpit.Client.SingleToAsync(to, Cancel)).GetProperty("Text").GetString();
        Assert.Contains("expires in 7 minutes", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_recipient_fails_at_once()
    {
        await using var picky = await MailpitContainer.StartAsync(new Dictionary<string, string> { ["MP_SMTP_ALLOWED_RECIPIENTS"] = @"@allowed\.example\.com$" }, Cancel);
        var (host, _, admin, client, project, clock) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SaveSmtpAsync(admin, PlainSettings(picky), Cancel);
        await host.QueueAuthEmailAsync(LinkEmail(project, AuthEmailKind.PasswordReset, "ada@refused.example.com", "https://app.example.com/r", clock.GetUtcNow().AddHours(1)), Cancel);

        await host.Jobs().RunJobsOnceAsync(Cancel);

        var row = await OnlyRowAsync(client, admin, project);
        Assert.Equal("failed", row.GetProperty("status").GetString());
        Assert.Equal(1, row.GetProperty("attempts").GetInt32());
        Assert.StartsWith("550 ", row.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_queues_last_try_marks_the_row_failed()
    {
        var (host, owner, admin, client, project, clock) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SaveSmtpAsync(admin, ClosedSettings(), Cancel);
        await host.QueueAuthEmailAsync(LinkEmail(project, AuthEmailKind.MagicLink, "ada@users.example.com", "https://app.example.com/l", clock.GetUtcNow().AddDays(1)), Cancel);
        await ExecuteAsync(owner, "UPDATE core.jobs SET attempts = 99 WHERE kind = 'email.send_auth'", Cancel);

        await host.Jobs().RunJobsOnceAsync(Cancel);

        var row = await OnlyRowAsync(client, admin, project);
        Assert.Equal("failed", row.GetProperty("status").GetString());
        Assert.Equal(1, row.GetProperty("attempts").GetInt32());
    }

    [Fact]
    public async Task A_sent_email_is_not_sent_again_when_its_job_runs_twice()
    {
        var (host, owner, admin, client, project, clock) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        var to = $"once-{Guid.NewGuid():N}@users.example.com";
        await host.QueueAuthEmailAsync(LinkEmail(project, AuthEmailKind.MagicLink, to, "https://app.example.com/l", clock.GetUtcNow().AddHours(1)), Cancel);
        var payload = JsonSerializer.Deserialize(
            (await ScalarAsync<string>(owner, "SELECT payload::text FROM core.jobs WHERE kind = 'email.send_auth'", Cancel))!,
            EmailJsonContext.Default.SendAuthEmailPayload)!;

        await host.Jobs().RunJobsOnceAsync(Cancel);
        await mailpit.Mailpit.Client.SingleToAsync(to, Cancel);
        await host.EnqueueJobAsync(EmailJobs.SendAuth, payload, Cancel, new Infrastructure.Jobs.EnqueueOptions { ProjectId = payload.ProjectId });
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(1, await mailpit.Mailpit.Client.CountToAsync(to, Cancel));
        var row = await OnlyRowAsync(client, admin, project);
        Assert.Equal("sent", row.GetProperty("status").GetString());
        Assert.Equal(1, row.GetProperty("attempts").GetInt32());
    }

    [Fact]
    public async Task A_project_deleted_before_the_job_runs_ends_it_with_nothing_sent_or_written()
    {
        var (host, owner, admin, client, project, clock) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        var to = $"gone-{Guid.NewGuid():N}@users.example.com";
        await host.QueueAuthEmailAsync(LinkEmail(project, AuthEmailKind.Verification, to, "https://app.example.com/v", clock.GetUtcNow().AddHours(1)), Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(to, Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.messages", Cancel));
    }
}
