using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The fan out in batches: every subscriber once, a rerun that adds no second row, the skipped users (spec 0054, AC-14, AC-17).</summary>
public sealed class EmailFanOutTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_topic_of_1203_users_fans_out_in_batches_once_even_when_a_run_starts_again()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel);
        await client.SaveSmtpAsync(admin, new { host = "smtp.example.com", port = 587, security = "starttls", from_address = "auth@example.com" }, Cancel);
        var topic = await client.CreateTopicAsync(project, "news", Cancel);
        var projectId = Orvano.Wire.Ids.ProjectId.Parse(project.Id, null).Value;
        var topicId = Orvano.Wire.Ids.EmailTopicId.Parse(topic.GetProperty("id").GetString()!, null).Value;

        // 1,201 users with an address, one blocked and one without an address, all subscribed a minute ago.
        var users = Enumerable.Range(0, 1203).Select(_ => Guid.CreateVersion7()).ToArray();
        var emails = users.Select((u, i) => i == 1202 ? null : $"u{u:N}@users.example.com").ToArray();
        await ExecuteAsync(owner, """
            INSERT INTO auth.users (id, project_id, email, email_normalized, blocked_at, created_at, updated_at)
            SELECT u, $2, e, e, CASE WHEN n = 1202 THEN now() END, now(), now() FROM unnest($1::uuid[], $3::text[]) WITH ORDINALITY AS x(u, e, n)
            """, Cancel, users, projectId, emails);
        await ExecuteAsync(owner, """
            INSERT INTO email.topic_subscriptions (topic_id, user_id, project_id, state, changed_by, created_at, updated_at)
            SELECT $2, u, $3, 'subscribed', 'server', now() - interval '1 minute', now() - interval '1 minute' FROM unnest($1::uuid[]) AS u
            """, Cancel, users, topicId, projectId);

        var send = await client.SendEmailAsync(project, new { topic = "news", subject = "News", text = "Hi" }, Cancel);
        Assert.Equal(1203, send.GetProperty("recipients").GetProperty("estimated").GetInt32());

        // Keep a second copy of the fan out job for later, not due yet.
        await ExecuteAsync(owner, """
            INSERT INTO core.jobs (id, kind, payload, organization_id, project_id, state, run_at, attempts, created_at)
            SELECT gen_random_uuid(), kind, payload, organization_id, project_id, 'queued', now() + interval '1 day', 0, created_at FROM core.jobs WHERE kind = 'email.expand_send'
            """, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await ExecuteAsync(owner, "UPDATE core.jobs SET run_at = now() + interval '1 day' WHERE kind = 'email.send_message'", Cancel);

        Assert.Equal(1201L, await ScalarAsync<long>(owner, "SELECT count(DISTINCT user_id) FROM email.messages WHERE kind = 'send'", Cancel));
        Assert.Equal(1201L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_message'", Cancel));
        Assert.True(await ScalarAsync<bool>(owner, "SELECT expanded FROM email.sends", Cancel));
        var counted = await client.GetSendAsync(project, send.GetProperty("id").GetString()!, Cancel);
        Assert.Equal("sending", counted.GetProperty("status").GetString());
        Assert.Equal(1201, counted.GetProperty("recipients").GetProperty("queued").GetInt32());
        Assert.Equal(2, counted.GetProperty("recipients").GetProperty("skipped").GetInt32());

        // A run that died after its second batch: rows past the 1,000th user are gone and the bookmark sits at the 500th.
        var ordered = users.Order().ToArray();
        await ExecuteAsync(owner, "DELETE FROM email.messages WHERE kind = 'send' AND user_id > $1", Cancel, ordered[999]);
        await ExecuteAsync(owner, "DELETE FROM core.jobs WHERE kind = 'email.send_message' AND NOT EXISTS (SELECT 1 FROM email.messages m WHERE core.jobs.payload->>'email_id' = core.typeid('eml', m.id))", Cancel);
        await ExecuteAsync(owner, "UPDATE email.sends SET expanded = false, expanded_through = $1, skipped = 0", Cancel, ordered[499]);
        await ExecuteAsync(owner, "UPDATE core.jobs SET run_at = now() WHERE kind = 'email.expand_send'", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(1201L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.messages WHERE kind = 'send'", Cancel));
        Assert.Equal(1201L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_message'", Cancel));
        Assert.True(await ScalarAsync<bool>(owner, "SELECT expanded FROM email.sends", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.expand_send'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type LIKE 'email_send.%'", Cancel));
    }
}
