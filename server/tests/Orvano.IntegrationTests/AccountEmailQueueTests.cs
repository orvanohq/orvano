using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Contracts;
using Orvano.Modules.Email.AccountEmails;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The account email seam, <c>IAccountEmails</c>: its rules, the commit it waits for, the sealed link (spec 0024, AC-6, AC-7).</summary>
public sealed class AccountEmailQueueTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static string NewEmail() => $"q{Guid.NewGuid():N}@account.example.com";

    public static TheoryData<string> BrokenRules() => new()
    {
        "a bad recipient", "an ftp link", "a relative link", "a link over 2048 characters", "an expiry already passed", "an expiry over 30 days",
        "no organization", "an organization over 200 characters", "an inviter over 200 characters", "an invitation with no ID",
        "an invitation with an unknown role", "a reset with no account",
    };

    private static AccountEmailRequest Broken(string rule)
    {
        var soon = DateTimeOffset.UtcNow.AddHours(1);
        var reset = ResetEmail("ada@account.example.com", "https://orvano.example.com/console/reset-password/#orc_x", soon);
        var invite = InviteEmail("ada@account.example.com", "https://orvano.example.com/console/invite/#ori_x", soon);
        return rule switch
        {
            "a bad recipient" => reset with { To = "not an email" },
            "an ftp link" => reset with { Link = "ftp://orvano.example.com/reset" },
            "a relative link" => reset with { Link = "/console/reset-password/#orc_x" },
            "a link over 2048 characters" => reset with { Link = "https://orvano.example.com/" + new string('a', AccountEmails.MaxLinkLength) },
            "an expiry already passed" => reset with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
            "an expiry over 30 days" => reset with { ExpiresAt = DateTimeOffset.UtcNow.AddDays(31) },
            "no organization" => reset with { OrganizationName = " " },
            "an organization over 200 characters" => reset with { OrganizationName = new string('o', AccountEmails.MaxNameLength + 1) },
            "an inviter over 200 characters" => invite with { InviterName = new string('g', AccountEmails.MaxNameLength + 1) },
            "an invitation with no ID" => invite with { InvitationId = null },
            "an invitation with an unknown role" => invite with { Role = "owner" },
            "a reset with no account" => reset with { AccountId = null },
            _ => throw new ArgumentOutOfRangeException(nameof(rule), rule, null),
        };
    }

    [Theory]
    [MemberData(nameof(BrokenRules))]
    public async Task A_request_that_breaks_a_rule_throws_and_queues_nothing(string rule)
    {
        // covers: AC-6
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;

        await Assert.ThrowsAsync<ArgumentException>(() => host.QueueAccountEmailAsync(Broken(rule), Cancel));

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_account'", Cancel));
    }

    [Fact]
    public async Task A_rolled_back_queue_sends_nothing_and_a_committed_one_holds_its_link_only_sealed()
    {
        // covers: AC-6, and AC-7 (a link no invitation or reset carries is never sent)
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        var dropped = NewEmail();
        var kept = NewEmail();
        var secret = "orc_" + Guid.NewGuid().ToString("N");
        var expires = DateTimeOffset.UtcNow.AddHours(1);

        await host.QueueAccountEmailAsync(ResetEmail(dropped, $"https://orvano.example.com/console/reset-password/#{secret}", expires), Cancel, commit: false);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_account'", Cancel));

        var id = await host.QueueAccountEmailAsync(InviteEmail(kept, $"https://orvano.example.com/console/invite/#{secret}", expires), Cancel);
        var payload = Assert.Single(await ColumnAsync(owner, "SELECT payload::text FROM core.jobs WHERE kind = 'email.send_account'", Cancel));
        Assert.DoesNotContain(secret, payload, StringComparison.Ordinal);
        Assert.DoesNotContain("/console/", payload, StringComparison.Ordinal);
        using (var json = JsonDocument.Parse(payload))
        {
            Assert.False(string.IsNullOrEmpty(json.RootElement.GetProperty("sealed").GetString()));
        }

        // No invitation carries this email's ID, so the job marks it failed and sends nothing.
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(kept, Cancel));
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(dropped, Cancel));
        Assert.Equal([$"failed|{SendAccountEmailJob.NotCurrent}"],
            await ColumnAsync(owner, "SELECT status || '|' || error FROM email.account_messages WHERE id = $1", Cancel, id.Value));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.account_messages WHERE to_address = $1", Cancel, dropped));
    }

    [Fact]
    public async Task IsConfigured_follows_the_smtp_settings()
    {
        // covers: AC-3 (the seam Auth asks before it queues)
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await using var scope = host.Services.CreateAsyncScope();
        var emails = scope.ServiceProvider.GetRequiredService<IAccountEmails>();

        Assert.False(await emails.IsConfiguredAsync(Cancel));
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        Assert.True(await emails.IsConfiguredAsync(Cancel));
    }
}
