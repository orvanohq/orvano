using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Emailed invite links (spec 0024, AC-2 to AC-5 and AC-7): the flag, the email itself, its status and stale links.</summary>
public sealed class InvitationEmailTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static string NewEmail() => $"i{Guid.NewGuid():N}@invited.example.com";

    private async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin, HttpClient Client)> StartAsync(bool smtp = true)
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        var client = host.Client();
        if (smtp)
        {
            await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        }

        return (host, owner, admin, client);
    }

    private static async Task<JsonElement> InviteAsync(HttpClient client, TestSession admin, object body) =>
        await JsonAsync(await client.SendAsync(Request(HttpMethod.Post, "/v1/invitations", admin, body), Cancel), HttpStatusCode.Created, Cancel);

    private static async Task<JsonElement> GetAsync(HttpClient client, TestSession admin, string id) =>
        await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, $"/v1/invitations/{id}", admin), Cancel), HttpStatusCode.OK, Cancel);

    [Fact]
    public async Task An_invite_emails_its_exact_link_from_the_instance_sender_and_its_status_becomes_sent()
    {
        var (host, owner, admin, client) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var to = NewEmail();

        var body = await InviteAsync(client, admin, new { email = to, role = "developer" });
        var delivery = body.GetProperty("email_delivery");
        Assert.StartsWith("eml_", delivery.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.Equal("queued", delivery.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, delivery.GetProperty("error").ValueKind);
        Assert.Equal(JsonValueKind.Null, delivery.GetProperty("sent_at").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("email_skipped").ValueKind);
        var link = body.GetProperty("accept_url").GetString()!;
        Assert.Equal($"{OrvanoAppFactory.TestPublicUrl}/console/invite/#{body.GetProperty("token").GetString()}", link);
        Assert.Equal(["true"], await ColumnAsync(owner, "SELECT payload->>'emailed' FROM core.outbox_events WHERE type = 'invitation.created'", Cancel));

        // Before the job's first step there is no record: a live invitation reads queued.
        var id = body.GetProperty("id").GetString()!;
        Assert.Equal("queued", (await GetAsync(client, admin, id)).GetProperty("email_delivery").GetProperty("status").GetString());

        await host.Jobs().RunJobsOnceAsync(Cancel);
        var message = await mailpit.Mailpit.Client.SingleToAsync(to, Cancel);
        Assert.Equal($"{Name} invited you to {Organization} on Orvano", message.GetProperty("Subject").GetString());
        Assert.Equal("auth@orvano.example.com", message.GetProperty("From").GetProperty("Address").GetString());
        Assert.Equal("Orvano", message.GetProperty("From").GetProperty("Name").GetString());
        var text = message.GetProperty("Text").GetString()!;
        Assert.Contains(link, text, StringComparison.Ordinal);
        Assert.Contains($"{Name} invited {to} to join {Organization} on Orvano as a developer.", text, StringComparison.Ordinal);
        Assert.Contains("This link works for 7 days.", text, StringComparison.Ordinal);
        Assert.Contains("Anyone with this link can join as a developer, so don't forward it.", text, StringComparison.Ordinal);
        Assert.Contains(link, message.GetProperty("HTML").GetString()!, StringComparison.Ordinal);
        Assert.Equal($"{delivery.GetProperty("id").GetString()}@orvano.example.com", message.GetProperty("MessageID").GetString());

        var read = (await GetAsync(client, admin, id)).GetProperty("email_delivery");
        Assert.Equal("sent", read.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, read.GetProperty("sent_at").ValueKind);
    }

    [Fact]
    public async Task Send_email_false_and_no_smtp_queue_nothing_and_say_why()
    {
        var (host, owner, admin, client) = await StartAsync(smtp: false);
        await using var _h = host;
        using var _c = client;

        var noSmtp = await InviteAsync(client, admin, new { email = NewEmail(), role = "viewer" });
        Assert.Equal(JsonValueKind.Null, noSmtp.GetProperty("email_delivery").ValueKind);
        Assert.Equal("smtp_not_configured", noSmtp.GetProperty("email_skipped").GetString());

        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        var to = NewEmail();
        var notAsked = await InviteAsync(client, admin, new { email = to, role = "viewer", send_email = false });
        Assert.Equal(JsonValueKind.Null, notAsked.GetProperty("email_delivery").ValueKind);
        Assert.Equal("not_requested", notAsked.GetProperty("email_skipped").GetString());
        Assert.Equal(JsonValueKind.Null, (await GetAsync(client, admin, notAsked.GetProperty("id").GetString()!)).GetProperty("email_delivery").ValueKind);

        Assert.Equal(["false", "false"], await ColumnAsync(owner, "SELECT payload->>'emailed' FROM core.outbox_events WHERE type = 'invitation.created'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_account'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.invitations WHERE email_id IS NOT NULL", Cancel));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(to, Cancel));
    }

    [Fact]
    public async Task A_replaced_or_revoked_link_waiting_for_its_email_is_never_sent()
    {
        var (host, _, admin, client) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var replacedTo = NewEmail();
        var revokedTo = NewEmail();

        var first = await InviteAsync(client, admin, new { email = replacedTo, role = "viewer" });
        var second = await InviteAsync(client, admin, new { email = replacedTo, role = "viewer" });
        Assert.True(second.GetProperty("replaced").GetBoolean());
        var revoked = await InviteAsync(client, admin, new { email = revokedTo, role = "viewer" });
        using (var response = await client.SendAsync(Request(HttpMethod.Delete, $"/v1/invitations/{revoked.GetProperty("id").GetString()}", admin), Cancel))
        {
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }

        await host.Jobs().RunJobsOnceAsync(Cancel);
        var message = await mailpit.Mailpit.Client.SingleToAsync(replacedTo, Cancel);
        Assert.Contains(second.GetProperty("accept_url").GetString()!, message.GetProperty("Text").GetString()!, StringComparison.Ordinal);
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(revokedTo, Cancel));

        var rows = (await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/email/account_messages?status=failed", admin), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal("Not sent: the link was replaced, used or revoked.", r.GetProperty("error").GetString()));
        Assert.Contains(rows, r => r.GetProperty("id").GetString() == first.GetProperty("email_delivery").GetProperty("id").GetString());
        Assert.Contains(rows, r => r.GetProperty("id").GetString() == revoked.GetProperty("email_delivery").GetProperty("id").GetString());
    }

    [Fact]
    public async Task An_expired_invitation_whose_email_never_ran_reads_no_delivery()
    {
        var (host, owner, admin, client) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        var body = await InviteAsync(client, admin, new { email = NewEmail(), role = "viewer" });
        var id = body.GetProperty("id").GetString()!;
        await ExecuteAsync(owner, "UPDATE auth.invitations SET created_at = now() - interval '2 hours', expires_at = now() - interval '1 hour'", Cancel);

        var read = await GetAsync(client, admin, id);
        Assert.True(read.GetProperty("expired").GetBoolean());
        Assert.Equal(JsonValueKind.Null, read.GetProperty("email_delivery").ValueKind);
        var listed = (await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/invitations", admin), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("data").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("email_delivery").ValueKind);
    }

    [Fact]
    public async Task A_dry_run_answers_a_queued_email_but_queues_and_stores_nothing()
    {
        var (host, owner, admin, client) = await StartAsync();
        await using var _h = host;
        using var _c = client;
        using var request = Request(HttpMethod.Post, "/v1/invitations", admin, new { email = NewEmail(), role = "viewer" });
        request.Headers.Add("Orvano-Dry-Run", "true");

        var dry = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(201, dry.GetProperty("status").GetInt32());
        var body = dry.GetProperty("result");

        Assert.Equal("queued", body.GetProperty("email_delivery").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("token").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("accept_url").ValueKind);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_account'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.invitations", Cancel));
    }
}
