using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Contracts;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The auth email seam, <c>IAuthEmails</c>, end to end through the job and a real Mailpit (spec 0017, AC-12, AC-13).</summary>
public sealed class AuthEmailQueueTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_kind_queued_in_a_committed_transaction_arrives_with_its_link_or_code_from_the_projects_name()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Acme \"Shop\"", Cancel);
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        var expires = DateTimeOffset.UtcNow.AddMinutes(30);
        var link = "https://app.example.com/verify?token=secret-link-" + Guid.NewGuid().ToString("N");
        var code = "K7Q2XP";
        var to = new Dictionary<AuthEmailKind, string>();
        foreach (var kind in Enum.GetValues<AuthEmailKind>())
        {
            to[kind] = $"{kind.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@users.example.com";
        }

        var ids = new Dictionary<AuthEmailKind, string>();
        foreach (var (kind, address) in to)
        {
            var request = kind == AuthEmailKind.Passcode ? CodeEmail(project, address, code, expires) : LinkEmail(project, kind, address, link, expires);
            ids[kind] = (await host.QueueAuthEmailAsync(request, Cancel)).ToString();
        }

        // The job rows hold only the sealed variables: no link, no code.
        var payloads = await ColumnAsync(owner, "SELECT payload::text FROM core.jobs WHERE kind = 'email.send_auth'", Cancel);
        Assert.Equal(4, payloads.Count);
        Assert.All(payloads, p =>
        {
            Assert.DoesNotContain("secret-link", p, StringComparison.Ordinal);
            Assert.DoesNotContain(code, p, StringComparison.Ordinal);
            Assert.Contains("\"sealed\"", p, StringComparison.Ordinal);
        });
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.messages", Cancel));

        await host.Jobs().RunJobsOnceAsync(Cancel);

        var verification = await mailpit.Mailpit.Client.SingleToAsync(to[AuthEmailKind.Verification], Cancel);
        Assert.Equal("Confirm your email for Acme \"Shop\"", verification.GetProperty("Subject").GetString());
        Assert.Equal("Acme \"Shop\"", verification.GetProperty("From").GetProperty("Name").GetString());
        Assert.Equal("auth@orvano.example.com", verification.GetProperty("From").GetProperty("Address").GetString());
        Assert.Contains(link, verification.GetProperty("Text").GetString(), StringComparison.Ordinal);
        Assert.Contains(link, verification.GetProperty("HTML").GetString(), StringComparison.Ordinal);
        Assert.Contains("30 minutes", verification.GetProperty("Text").GetString(), StringComparison.Ordinal);
        Assert.Equal($"{ids[AuthEmailKind.Verification]}@orvano.example.com", verification.GetProperty("MessageID").GetString());

        var passcode = await mailpit.Mailpit.Client.SingleToAsync(to[AuthEmailKind.Passcode], Cancel);
        Assert.Equal($"Your Acme \"Shop\" code: {code}", passcode.GetProperty("Subject").GetString());
        Assert.Contains(code, passcode.GetProperty("Text").GetString(), StringComparison.Ordinal);

        var magic = await mailpit.Mailpit.Client.SingleToAsync(to[AuthEmailKind.MagicLink], Cancel);
        Assert.Equal("Your sign in link for Acme \"Shop\"", magic.GetProperty("Subject").GetString());
        var reset = await mailpit.Mailpit.Client.SingleToAsync(to[AuthEmailKind.PasswordReset], Cancel);
        Assert.Equal("Reset your Acme \"Shop\" password", reset.GetProperty("Subject").GetString());

        var list = await client.ListEmailsAsync(admin, project, Cancel);
        var rows = list.GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(4, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.Equal("sent", r.GetProperty("status").GetString());
            Assert.Equal(1, r.GetProperty("attempts").GetInt32());
            Assert.Equal(JsonValueKind.Null, r.GetProperty("error").ValueKind);
            Assert.NotEqual(JsonValueKind.Null, r.GetProperty("sent_at").ValueKind);
        });
        Assert.Equal(ids.Values.Order(StringComparer.Ordinal), rows.Select(r => r.GetProperty("id").GetString()!).Order(StringComparer.Ordinal));
        Assert.Empty(await ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE type LIKE 'email%' OR type LIKE 'auth_email%'", Cancel));
    }

    [Fact]
    public async Task A_custom_template_applies_at_send_time_and_a_rolled_back_queue_sends_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        var expires = DateTimeOffset.UtcNow.AddHours(2);
        var dropped = $"dropped-{Guid.NewGuid():N}@users.example.com";
        var kept = $"kept-{Guid.NewGuid():N}@users.example.com";

        await host.QueueAuthEmailAsync(LinkEmail(project, AuthEmailKind.MagicLink, dropped, "https://app.example.com/a", expires), Cancel, commit: false);
        await host.QueueAuthEmailAsync(LinkEmail(project, AuthEmailKind.MagicLink, kept, "https://app.example.com/b", expires), Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_auth'", Cancel));

        // Edited after queueing, before the send: the edit applies.
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, "/v1/email/auth_templates/magic_link", admin, project,
            new { subject = "Hello {{email}}, sign in to {{app_name}} within {{ expires_in }}" }), Cancel), HttpStatusCode.OK, Cancel);

        await host.Jobs().RunJobsOnceAsync(Cancel);

        var sent = await mailpit.Mailpit.Client.SingleToAsync(kept, Cancel);
        Assert.Equal($"Hello {kept}, sign in to Store within 2 hours", sent.GetProperty("Subject").GetString());
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(dropped, Cancel));
    }

    [Fact]
    public async Task IsConfigured_follows_the_smtp_settings()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await using var scope = host.Services.CreateAsyncScope();
        var emails = scope.ServiceProvider.GetRequiredService<IAuthEmails>();

        var project = Orvano.Wire.Ids.ProjectId.New();
        Assert.False(await emails.IsConfiguredAsync(project, Cancel));
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        Assert.True(await emails.IsConfiguredAsync(project, Cancel));
    }

    [Fact]
    public async Task A_request_that_breaks_the_rules_throws_and_queues_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var soon = DateTimeOffset.UtcNow.AddMinutes(10);

        await Assert.ThrowsAsync<ArgumentException>(() => host.QueueAuthEmailAsync(LinkEmail(project, AuthEmailKind.Verification, "not an email", "https://a.example.com", soon), Cancel));
        await Assert.ThrowsAsync<ArgumentException>(() => host.QueueAuthEmailAsync(CodeEmail(project, "a@example.com", "12", soon), Cancel));
        await Assert.ThrowsAsync<ArgumentException>(() => host.QueueAuthEmailAsync(LinkEmail(project, AuthEmailKind.MagicLink, "a@example.com", "ftp://a.example.com", soon), Cancel));
        await Assert.ThrowsAsync<ArgumentException>(() => host.QueueAuthEmailAsync(LinkEmail(project, AuthEmailKind.MagicLink, "a@example.com", "https://a.example.com", DateTimeOffset.UtcNow.AddDays(8)), Cancel));

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_auth'", Cancel));
    }
}
