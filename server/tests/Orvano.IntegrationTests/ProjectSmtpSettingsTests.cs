using System.Net;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Email.Smtp;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>A project's own SMTP settings: the row, the guard, and which settings each email uses (spec 0054, AC-21, AC-22).</summary>
public sealed class ProjectSmtpSettingsTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static HttpRequestMessage Smtp(HttpMethod method, TestSession session, string project, object? json = null, string path = "") =>
        InProject(method, "/v1/email/project_smtp" + path, session, project, json);

    private object ProjectSettings(string from) =>
        new { host = mailpit.Mailpit.Host, port = mailpit.Mailpit.SmtpPort, security = "none", from_address = from, from_name = (string?)null };

    [Fact]
    public async Task The_project_row_seals_its_password_writes_its_events_and_stays_in_its_project()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);

        var before = await JsonAsync(await client.SendAsync(Smtp(HttpMethod.Get, admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(before.GetProperty("configured").GetBoolean());

        var saved = await JsonAsync(await client.SendAsync(Smtp(HttpMethod.Patch, admin, project, new
        {
            host = "smtp.store.example.com",
            port = 465,
            security = "tls",
            username = "store",
            password = "pr0ject-smtp-secret",
            from_address = "hello@store.example.com",
        }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(saved.GetProperty("configured").GetBoolean());
        Assert.True(saved.GetProperty("has_password").GetBoolean());
        Assert.False(saved.TryGetProperty("password", out _));

        var stored = await ScalarAsync<byte[]>(owner, "SELECT password FROM email.project_smtp_settings", Cancel);
        Assert.Equal("pr0ject-smtp-secret", await host.UnprotectAsync(SecretScope.ForProject(Orvano.Wire.Ids.ProjectId.Parse(project, null)), stored!,
            context: SmtpSettings.PasswordContext, purpose: ProjectSmtpSettingsStore.PasswordPurpose));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'project_smtp_settings.updated'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE payload::text LIKE '%pr0ject%'", Cancel));

        // Another project and the instance are untouched.
        Assert.False((await JsonAsync(await client.SendAsync(Smtp(HttpMethod.Get, admin, other), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("configured").GetBoolean());
        Assert.False((await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/email/smtp", admin), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("configured").GetBoolean());

        // auth_template.list says the project can send, the other cannot.
        Assert.True((await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/email/auth_templates", admin, project), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("smtp_configured").GetBoolean());
        Assert.False((await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/email/auth_templates", admin, other), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("smtp_configured").GetBoolean());

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Smtp(HttpMethod.Delete, admin, project), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Smtp(HttpMethod.Delete, admin, project), Cancel)).StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'project_smtp_settings.deleted'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.project_smtp_settings", Cancel));
    }

    [Theory]
    [InlineData("developer")]
    [InlineData("viewer")]
    public async Task Only_admins_change_the_project_settings_and_viewers_read_them(string role)
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, member) = await host.JoinAsync(admin, role, Cancel);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Smtp(HttpMethod.Get, member, project), Cancel)).StatusCode);
        await ProblemAsync(await client.SendAsync(Smtp(HttpMethod.Patch, member, project, ProjectSettings("a@example.com")), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await client.SendAsync(Smtp(HttpMethod.Delete, member, project), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await client.SendAsync(Smtp(HttpMethod.Post, member, project, path: "/test"), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
    }

    [Fact]
    public async Task The_test_goes_to_the_callers_own_address_through_the_project_settings()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await ProblemAsync(await client.SendAsync(Smtp(HttpMethod.Post, admin, project, path: "/test"), Cancel), HttpStatusCode.Conflict, "email.smtp_not_configured");

        var from = $"p{Guid.NewGuid():N}@store.example.com";
        await JsonAsync(await client.SendAsync(Smtp(HttpMethod.Patch, admin, project, ProjectSettings(from)), Cancel), HttpStatusCode.OK, Cancel);
        await mailpit.Mailpit.Client.ClearAsync(Cancel);
        Assert.True((await client.SendAsync(Smtp(HttpMethod.Post, admin, project, path: "/test"), Cancel)).IsSuccessStatusCode);
        var message = await mailpit.Mailpit.Client.SingleToAsync(Email, Cancel);
        Assert.Equal(from, message.GetProperty("From").GetProperty("Address").GetString());
    }

    [Fact]
    public async Task A_private_host_is_refused_unless_the_setting_allows_it()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Email:Smtp:AllowPrivateHosts"] = "false" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await JsonAsync(await client.SendAsync(Smtp(HttpMethod.Patch, admin, project,
            new { host = "127.0.0.1", port = mailpit.Mailpit.SmtpPort, security = "starttls", from_address = "a@example.com" }), Cancel), HttpStatusCode.OK, Cancel);

        var problem = await ProblemAsync(await client.SendAsync(Smtp(HttpMethod.Post, admin, project, path: "/test"), Cancel), HttpStatusCode.BadGateway, "email.send_failed");
        Assert.Contains("The SMTP host resolves to a private address, or to this server itself.", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // The instance's own settings are the admin's and are not checked.
        await client.SaveSmtpAsync(admin, new { host = "127.0.0.1", port = mailpit.Mailpit.SmtpPort, security = "none", from_address = "a@example.com" }, Cancel);
        Assert.True((await client.TestSmtpAsync(admin, "x@example.com", Cancel)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task A_projects_own_server_needs_encryption_and_settings_saved_without_it_stay_until_they_change()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Email:Smtp:AllowPrivateHosts"] = "false" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        async Task RefusedAsync(object body)
        {
            var problem = await ProblemAsync(await client.SendAsync(Smtp(HttpMethod.Patch, admin, project, body), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
            var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
            Assert.Equal(("security", "encryption_required"), (error.GetProperty("field").GetString(), error.GetProperty("code").GetString()));
        }

        await RefusedAsync(new { host = "smtp.example.com", port = 25, security = "none", from_address = "a@example.com" });
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.project_smtp_settings", Cancel));
        await JsonAsync(await client.SendAsync(Smtp(HttpMethod.Patch, admin, project, new { host = "127.0.0.1", port = 25, security = "starttls", from_address = "a@example.com" }), Cancel),
            HttpStatusCode.OK, Cancel);
        await RefusedAsync(new { security = "none" });

        // Settings saved before this rule still answer and are still used (the test reaches the host check)...
        await ExecuteAsync(owner, "UPDATE email.project_smtp_settings SET security = 'none'", Cancel);
        var saved = await JsonAsync(await client.SendAsync(Smtp(HttpMethod.Get, admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("none", saved.GetProperty("security").GetString());
        var sent = await ProblemAsync(await client.SendAsync(Smtp(HttpMethod.Post, admin, project, path: "/test"), Cancel), HttpStatusCode.BadGateway, "email.send_failed");
        Assert.Contains("resolves to a private address", sent.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // ...and the next change has to turn encryption on.
        await RefusedAsync(new { from_name = "Store" });
        await JsonAsync(await client.SendAsync(Smtp(HttpMethod.Patch, admin, project, new { from_name = "Store", security = "tls", port = 465 }), Cancel), HttpStatusCode.OK, Cancel);

        // The instance's own relay keeps its choice.
        await client.SaveSmtpAsync(admin, new { host = "relay.internal", port = 25, security = "none", from_address = "a@example.com" }, Cancel);
    }

    [Fact]
    public async Task Auth_emails_and_sends_use_the_project_settings_with_no_fallback_and_others_use_the_instance()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit, from: "instance@orvano.example.com"), Cancel);
        var own = await client.EmailProjectAsync(admin, null, Cancel, "Own");
        var plain = await client.EmailProjectAsync(admin, null, Cancel, "Plain");
        var from = $"p{Guid.NewGuid():N}@own.example.com";
        await JsonAsync(await client.SendAsync(Smtp(HttpMethod.Patch, admin, own.Id, ProjectSettings(from)), Cancel), HttpStatusCode.OK, Cancel);

        var (ownUser, ownEmail) = await client.NewUserAsync(own, Cancel);
        var (plainUser, plainEmail) = await client.NewUserAsync(plain, Cancel);
        await client.SendEmailAsync(own, new { user_ids = new[] { ownUser }, subject = "Hi", text = "Hi" }, Cancel);
        await client.SendEmailAsync(plain, new { user_ids = new[] { plainUser }, subject = "Hi", text = "Hi" }, Cancel);
        var ownLink = await host.QueueAuthEmailAsync(LinkEmail(own.Id, Orvano.Contracts.AuthEmailKind.MagicLink, ownEmail, "https://app.example.com/l", DateTimeOffset.UtcNow.AddHours(1)), Cancel);
        await host.DrainEmailAsync(owner, Cancel);

        Assert.Equal(from, (await mailpit.Mailpit.Client.NewestToAsync(ownEmail, 2, Cancel)).GetProperty("From").GetProperty("Address").GetString());
        Assert.Equal("instance@orvano.example.com", (await mailpit.Mailpit.Client.SingleToAsync(plainEmail, Cancel)).GetProperty("From").GetProperty("Address").GetString());
        Assert.Equal(2, await mailpit.Mailpit.Client.CountToAsync(ownEmail, Cancel));
        Assert.NotEqual(default, ownLink);

        // A project setting that fails does not fall back to the instance.
        await JsonAsync(await client.SendAsync(Smtp(HttpMethod.Patch, admin, own.Id, new { host = "127.0.0.1", port = ClosedPort() }), Cancel), HttpStatusCode.OK, Cancel);
        var (late, lateEmail) = await client.NewUserAsync(own, Cancel);
        await client.SendEmailAsync(own, new { user_ids = new[] { late }, subject = "Hi", text = "Hi" }, Cancel);
        await host.DrainEmailAsync(owner, Cancel);
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(lateEmail, Cancel));
        var row = (await client.ListEmailsAsync(admin, own.Id, Cancel, "?status=queued")).GetProperty("data")[0];
        Assert.StartsWith("Could not connect to 127.0.0.1:", row.GetProperty("error").GetString(), StringComparison.Ordinal);
    }
}
