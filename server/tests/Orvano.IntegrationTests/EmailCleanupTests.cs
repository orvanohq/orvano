using System.Net;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Email.AuthEmails;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>A deleted project takes its topics, subscriptions, sends and project SMTP settings; the trim takes old sends (spec 0054, AC-25); spec 0056 adds templates (AC-18).</summary>
public sealed class EmailCleanupTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] Tables = ["email.topics", "email.topic_subscriptions", "email.sends", "email.messages", "email.project_smtp_settings", "email.templates"];

    private static async Task<EmailProject> FillAsync(HttpClient client, TestSession admin, string name)
    {
        var project = await client.EmailProjectAsync(admin, null, Cancel, name);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, "/v1/email/project_smtp", admin, project.Id,
            new { host = "smtp.example.com", port = 587, security = "starttls", from_address = "a@example.com" }), Cancel), HttpStatusCode.OK, Cancel);
        await client.CreateTopicAsync(project, "news", Cancel);
        var (ada, _) = await client.NewUserAsync(project, Cancel);
        await client.AddSubscriberAsync(project, "news", ada, Cancel);
        await client.SendEmailAsync(project, new { user_ids = new[] { ada }, subject = "Hi", text = "Hi" }, Cancel);
        await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/templates", new { key = "welcome", name = "Welcome", subject = "Hi", text = "Hi" }), Cancel),
            HttpStatusCode.Created, Cancel);
        return project;
    }

    [Fact]
    public async Task Deleting_a_project_removes_its_email_rows_and_keeps_the_others()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.Consumers().RunConsumerOnceAsync("email_projects", Cancel);
        var gone = await FillAsync(client, admin, "Gone");
        var kept = await FillAsync(client, admin, "Kept");

        // Fan out both sends, so each project has a message row.
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await ExecuteAsync(owner, "DELETE FROM core.jobs WHERE kind = 'email.send_message'", Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{gone.Id}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("email_projects", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        foreach (var table in Tables)
        {
            Assert.Equal(0L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM {table} WHERE core.typeid('prj', project_id) = $1", Cancel, gone.Id));
            Assert.Equal(1L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM {table} WHERE core.typeid('prj', project_id) = $1", Cancel, kept.Id));
        }
    }

    [Fact]
    public async Task The_trim_removes_sends_past_the_retention_with_their_messages()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await FillAsync(client, admin, "Store");
        await client.SendEmailAsync(project, new { topic = "news", subject = "Hi", text = "Hi" }, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await ExecuteAsync(owner, "DELETE FROM core.jobs WHERE kind LIKE 'email.%'", Cancel);
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.messages", Cancel));

        // Only the older send is past the 30 day retention.
        await ExecuteAsync(owner, "UPDATE email.sends SET created_at = now() - interval '31 days', send_at = now() - interval '31 days' WHERE topic_id IS NULL", Cancel);
        await ExecuteAsync(owner, "UPDATE email.messages SET created_at = now() - interval '31 days' WHERE send_id IN (SELECT id FROM email.sends WHERE topic_id IS NULL)", Cancel);
        await host.EnqueueJobAsync(EmailJobs.TrimMessages, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.sends", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.messages", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type LIKE 'email_send.%'", Cancel));
    }
}
