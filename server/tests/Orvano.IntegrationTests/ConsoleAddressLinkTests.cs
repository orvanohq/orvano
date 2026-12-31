using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Orvano.Modules.Webhooks.Delivery;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.GitHubTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0105, AC-11: the links that leave the server by email or through GitHub, with the console on a host of its own.</summary>
public sealed class ConsoleAddressLinkTests(PostgresFixture postgres, MailpitFixture mailpit, GitHubStubFixture github)
    : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>, IClassFixture<GitHubStubFixture>
{
    private const string Api = "https://api.orvano.test";
    private const string Console = "https://console.orvano.test";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-11
    [Fact]
    public async Task A_member_is_emailed_the_console_address_and_an_end_user_the_api_address()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel,
            new Dictionary<string, string> { ["Api:PublicUrl"] = Api, ["Api:ConsoleUrl"] = Console });
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);

        var invited = $"i{Guid.NewGuid():N}@console.example.com";
        await client.InviteAsync(admin, invited, "developer", Cancel);
        await host.DrainEmailAsync(owner, Cancel);
        var invite = (await mailpit.Mailpit.Client.SingleToAsync(invited, Cancel)).GetProperty("Text").GetString()!;
        Assert.Contains(Console + "/console/invite/#", invite, StringComparison.Ordinal);
        Assert.DoesNotContain(Api, invite, StringComparison.Ordinal);

        var member = $"m{Guid.NewGuid():N}@console.example.com";
        await host.JoinAsync(admin, "developer", Cancel, member);
        var recovery = new HttpRequestMessage(HttpMethod.Post, Console + "/v1/account/password/recovery") { Content = JsonContent.Create(new { email = member }) };
        using (var asked = await client.SendAsync(recovery, Cancel))
        {
            Assert.Equal(HttpStatusCode.Accepted, asked.StatusCode);
        }

        await host.DrainEmailAsync(owner, Cancel);
        var reset = (await mailpit.Mailpit.Client.SingleToAsync(member, Cancel)).GetProperty("Text").GetString()!;
        Assert.Contains(Console + "/console/reset-password/#orc_", reset, StringComparison.Ordinal);
        Assert.DoesNotContain(Api, reset, StringComparison.Ordinal);

        var project = await client.EmailProjectAsync(admin, mailpit.Mailpit, Cancel, "Bakery");
        await client.CreateTopicAsync(project, "news", Cancel);
        var (ada, adaEmail) = await client.NewUserAsync(project, Cancel);
        await client.AddSubscriberAsync(project, "news", ada, Cancel);
        await client.SendEmailAsync(project, new { topic = "news", subject = "Hi", text = "Fresh bread." }, Cancel);
        await host.DrainEmailAsync(owner, Cancel);
        var message = await mailpit.Mailpit.Client.SingleToAsync(adaEmail, Cancel);
        var news = message.GetProperty("Text").GetString()!;
        Assert.Contains(Api + "/console/unsubscribe/#token=", news, StringComparison.Ordinal);
        Assert.DoesNotContain(Console, news, StringComparison.Ordinal);
        var headers = await mailpit.Mailpit.Client.HeadersAsync(message.GetProperty("ID").GetString()!, Cancel);
        Assert.StartsWith($"<{Api}/v1/email/unsubscribe?token=", headers.GetProperty("List-Unsubscribe")[0].GetString(), StringComparison.Ordinal);
    }

    // covers: AC-11
    [Fact]
    public async Task The_notice_of_a_webhook_that_turned_off_opens_the_console()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel,
            new Dictionary<string, string> { ["Api:PublicUrl"] = Api, ["Api:ConsoleUrl"] = Console });
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var id = (await client.CreateWebhookAsync(admin, project, "https://hooks.example.com/in", ["user.created"])).GetProperty("id").GetString()!;
        await ExecuteAsync(owner,
            "UPDATE webhooks.endpoints SET enabled = false, disabled_reason = 'failing', disabled_at = now(), failing_since = now() - interval '6 days'", Cancel);
        var disabledAt = new DateTimeOffset(await ScalarAsync<DateTime>(owner, "SELECT disabled_at FROM webhooks.endpoints", Cancel));

        await host.EnqueueJobAsync(WebhookJobs.NotifyDisabled,
            new NotifyDisabledPayload(Orvano.Wire.Ids.WebhookId.Parse(id, null), Orvano.Wire.Ids.ProjectId.Parse(project, null), disabledAt, "redirect"), Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await host.DrainEmailAsync(owner, Cancel);

        var text = (await mailpit.Mailpit.Client.SingleToAsync(Email, Cancel)).GetProperty("Text").GetString()!;
        Assert.Contains($"{Console}/console/project/webhooks/?project={project}&webhook={id}", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Api, text, StringComparison.Ordinal);
    }

    // covers: AC-11, AC-4
    [Fact]
    public async Task GitHub_returns_to_the_console_and_pushes_to_the_api_address()
    {
        const string LocalApi = "http://127.0.0.1:8080";
        const string LocalConsole = "http://console.localhost:8080";
        github.Stub.Reset();
        var (host, _, admin) = await StartWithGitHubAsync(postgres, github.Stub, more: new Dictionary<string, string> { ["Api:PublicUrl"] = LocalApi, ["Api:ConsoleUrl"] = LocalConsole });
        await using var _h = host;
        using var client = host.Client();
        client.BaseAddress = new Uri(LocalConsole);

        var (manifest, state, nonce) = await StartManifestAsync(client, admin);
        using (var parsed = JsonDocument.Parse(manifest.GetProperty("manifest").GetString()!))
        {
            var root = parsed.RootElement;
            Assert.Equal(LocalApi + "/github/webhook", root.GetProperty("hook_attributes").GetProperty("url").GetString());
            Assert.Equal(LocalConsole + "/github/app/callback", root.GetProperty("redirect_url").GetString());
        }

        github.Stub.Code = "code" + Guid.NewGuid().ToString("N");
        using var finished = await client.SendAsync(Callback(state, github.Stub.Code, nonce), Cancel);
        Assert.Equal(HttpStatusCode.SeeOther, finished.StatusCode);
        Assert.Equal(LocalConsole + "/console/settings/?github=created", finished.Headers.Location!.ToString());
    }
}
