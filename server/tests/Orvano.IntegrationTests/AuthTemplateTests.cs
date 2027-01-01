using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The project's four auth email templates (spec 0017, AC-7 to AC-10), with a real Mailpit for the test send.</summary>
public sealed class AuthTemplateTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] Kinds = ["verification", "magic_link", "passcode", "password_reset"];

    private static readonly string[] Fields = ["subject", "html", "text"];

    private static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, TestSession session, string project, object? json = null) =>
        client.SendAsync(InProject(method, "/v1/email/auth_templates" + path, session, project, json), Cancel);

    [Fact]
    public async Task The_list_answers_the_four_defaults_in_order_with_their_variables()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var list = await JsonAsync(await Send(client, HttpMethod.Get, "", admin, project), HttpStatusCode.OK, Cancel);

        Assert.False(list.GetProperty("smtp_configured").GetBoolean());
        var templates = list.GetProperty("templates").EnumerateArray().ToList();
        Assert.Equal(Kinds, templates.Select(t => t.GetProperty("kind").GetString()));
        Assert.All(templates, t =>
        {
            Assert.False(t.GetProperty("customized").GetBoolean());
            Assert.Equal(JsonValueKind.Null, t.GetProperty("updated_at").ValueKind);
            Assert.All(Fields, f => Assert.NotEmpty(t.GetProperty(f).GetString()!));
        });
        Assert.Equal("Confirm your email for {{app_name}}", templates[0].GetProperty("subject").GetString());
        Assert.Equal("Your {{app_name}} code: {{code}}", templates[2].GetProperty("subject").GetString());
        var variables = templates[2].GetProperty("variables").EnumerateArray().Select(v => (v.GetProperty("name").GetString(), v.GetProperty("required").GetBoolean())).ToList();
        Assert.Equal([("code", true), ("app_name", false), ("email", false), ("expires_in", false), ("expires_in_minutes", false)], variables);
        Assert.Equal("link", templates[1].GetProperty("variables")[0].GetProperty("name").GetString());

        var one = await JsonAsync(await Send(client, HttpMethod.Get, "/password_reset", admin, project), HttpStatusCode.OK, Cancel);
        Assert.Equal("Reset your {{app_name}} password", one.GetProperty("subject").GetString());
        await ProblemAsync(await Send(client, HttpMethod.Get, "/welcome", admin, project), HttpStatusCode.NotFound, "email.template_not_found");

        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        list = await JsonAsync(await Send(client, HttpMethod.Get, "", admin, project), HttpStatusCode.OK, Cancel);
        Assert.True(list.GetProperty("smtp_configured").GetBoolean());
    }

    [Fact]
    public async Task A_first_edit_copies_the_untouched_fields_and_writes_one_event_and_audit_row()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        var before = await JsonAsync(await Send(client, HttpMethod.Get, "/magic_link", admin, project), HttpStatusCode.OK, Cancel);

        var saved = await JsonAsync(await Send(client, HttpMethod.Patch, "/magic_link", admin, project, new { subject = "Sign in to {{ app_name }}" }), HttpStatusCode.OK, Cancel);

        Assert.True(saved.GetProperty("customized").GetBoolean());
        Assert.Equal("Sign in to {{ app_name }}", saved.GetProperty("subject").GetString());
        Assert.Equal(before.GetProperty("html").GetString(), saved.GetProperty("html").GetString());
        Assert.Equal(before.GetProperty("text").GetString(), saved.GetProperty("text").GetString());
        Assert.NotEqual(JsonValueKind.Null, saved.GetProperty("updated_at").ValueKind);
        var read = await JsonAsync(await Send(client, HttpMethod.Get, "/magic_link", admin, project), HttpStatusCode.OK, Cancel);
        Assert.Equal("Sign in to {{ app_name }}", read.GetProperty("subject").GetString());
        var untouched = await JsonAsync(await Send(client, HttpMethod.Get, "/magic_link", admin, other), HttpStatusCode.OK, Cancel);
        Assert.False(untouched.GetProperty("customized").GetBoolean());

        Assert.Equal(["auth_template.updated|magic_link|[\"subject\"]"], await ColumnAsync(owner,
            "SELECT type || '|' || (payload->>'kind') || '|' || (payload->'changed')::text FROM core.outbox_events WHERE type LIKE 'auth_template.%'", Cancel));
        Assert.Equal(["magic_link|false|true|Your sign in link for {{app_name}}"], await ColumnAsync(owner, """
            SELECT target_id || '|' || (diff->'before'->>'customized') || '|' || (diff->'after'->>'customized') || '|' || (diff->'before'->>'subject')
            FROM core.audit_events WHERE action = 'auth_template.updated'
            """, Cancel));

        // The same values again change nothing: 200 and no second event.
        await JsonAsync(await Send(client, HttpMethod.Patch, "/magic_link", admin, project, new { subject = "Sign in to {{ app_name }}" }), HttpStatusCode.OK, Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'auth_template.updated'", Cancel));
        await ProblemAsync(await Send(client, HttpMethod.Patch, "/magic_link", admin, project, new { }), HttpStatusCode.BadRequest, "request.validation_failed");
    }

    [Theory]
    [InlineData("subject", "Hi {{name}}", "unknown_variable")]
    [InlineData("subject", "Two\nlines", "invalid_format")]
    [InlineData("subject", "", "invalid_length")]
    [InlineData("html", "<p>No link here</p>", "missing_variable")]
    [InlineData("text", "Use {{code}}", "unknown_variable")]
    [InlineData("text", "No link", "missing_variable")]
    [InlineData("text", "{{link}}\0", "invalid_format")]
    public async Task A_bad_field_answers_400_on_that_field(string field, string value, string code)
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var problem = await ProblemAsync(await Send(client, HttpMethod.Patch, "/verification", admin, project, new Dictionary<string, string> { [field] = value }),
            HttpStatusCode.BadRequest, "request.validation_failed");

        var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
        Assert.Equal(field, error.GetProperty("field").GetString());
        Assert.Equal(code, error.GetProperty("code").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type LIKE 'auth_template.%'", Cancel));
    }

    [Fact]
    public async Task The_passcode_needs_its_code_and_a_too_long_html_is_refused()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var problem = await ProblemAsync(await Send(client, HttpMethod.Patch, "/passcode", admin, project, new { html = "<p>{{link}}</p>" }), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Contains("{{link}} is not a variable of the passcode email", problem.GetProperty("errors")[0].GetProperty("detail").GetString(), StringComparison.Ordinal);
        await JsonAsync(await Send(client, HttpMethod.Patch, "/passcode", admin, project, new { html = "<p>{{code}}</p>" }), HttpStatusCode.OK, Cancel);
        await ProblemAsync(await Send(client, HttpMethod.Patch, "/passcode", admin, project, new { html = "{{code}}" + new string('x', 100_000) }), HttpStatusCode.BadRequest, "request.validation_failed");
    }

    [Fact]
    public async Task Reset_goes_back_to_the_default_once_and_a_second_reset_writes_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await JsonAsync(await Send(client, HttpMethod.Patch, "/password_reset", admin, project, new { subject = "New password" }), HttpStatusCode.OK, Cancel);

        using (var reset = await Send(client, HttpMethod.Delete, "/password_reset", admin, project))
        {
            Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        }

        var read = await JsonAsync(await Send(client, HttpMethod.Get, "/password_reset", admin, project), HttpStatusCode.OK, Cancel);
        Assert.False(read.GetProperty("customized").GetBoolean());
        Assert.Equal("Reset your {{app_name}} password", read.GetProperty("subject").GetString());
        using (var again = await Send(client, HttpMethod.Delete, "/password_reset", admin, project))
        {
            Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
        }

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'auth_template.reset'", Cancel));
        Assert.Equal(["New password|null|false"], await ColumnAsync(owner, """
            SELECT (diff->'before'->>'subject') || '|' || coalesce(diff->'after'->>'subject', 'null') || '|' || (diff->'after'->>'customized')
            FROM core.audit_events WHERE action = 'auth_template.reset'
            """, Cancel));
        await ProblemAsync(await Send(client, HttpMethod.Delete, "/welcome", admin, project), HttpStatusCode.NotFound, "email.template_not_found");
    }

    [Fact]
    public async Task A_viewer_reads_but_cannot_edit_reset_or_test()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);

        await JsonAsync(await Send(client, HttpMethod.Get, "", viewer, project), HttpStatusCode.OK, Cancel);
        await ProblemAsync(await Send(client, HttpMethod.Patch, "/verification", viewer, project, new { subject = "Hi {{link}}" }), HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await Send(client, HttpMethod.Delete, "/verification", viewer, project), HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await Send(client, HttpMethod.Post, "/verification/test", viewer, project), HttpStatusCode.Forbidden, "auth.role_required");
    }

    [Fact]
    public async Task A_test_send_renders_the_current_version_from_the_project_name_to_the_callers_own_email()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Acme \"Shop\"", Cancel);
        var email = $"{Guid.NewGuid():N}@example.com";
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel, email);

        await ProblemAsync(await Send(client, HttpMethod.Post, "/magic_link/test", developer, project), HttpStatusCode.Conflict, "email.smtp_not_configured");
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        await JsonAsync(await Send(client, HttpMethod.Patch, "/magic_link", developer, project, new { html = "<p>Go: <a href=\"{{link}}\">{{link}}</a> {{email}}</p>" }), HttpStatusCode.OK, Cancel);

        var body = await JsonAsync(await Send(client, HttpMethod.Post, "/magic_link/test", developer, project), HttpStatusCode.OK, Cancel);

        Assert.Equal(email, body.GetProperty("to").GetString());
        var message = await mailpit.Mailpit.Client.SingleToAsync(email, Cancel);
        Assert.Equal("Your sign in link for Acme \"Shop\"", message.GetProperty("Subject").GetString());
        Assert.Equal("Acme \"Shop\"", message.GetProperty("From").GetProperty("Name").GetString());
        Assert.Equal("auth@orvano.example.com", message.GetProperty("From").GetProperty("Address").GetString());
        Assert.Contains("https://example.com/auth/sample?token=sample", message.GetProperty("Text").GetString(), StringComparison.Ordinal);
        Assert.Contains("https://example.com/auth/sample?token=sample", message.GetProperty("HTML").GetString(), StringComparison.Ordinal);
        Assert.Contains("15 minutes", message.GetProperty("Text").GetString(), StringComparison.Ordinal);
        Assert.Contains(email, message.GetProperty("HTML").GetString(), StringComparison.Ordinal);
        await ProblemAsync(await Send(client, HttpMethod.Post, "/welcome/test", developer, project), HttpStatusCode.NotFound, "email.template_not_found");
    }

    [Fact]
    public async Task A_dry_run_test_sends_nothing()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        var before = (await mailpit.Mailpit.Client.MessagesAsync(Cancel)).Count;
        using var request = InProject(HttpMethod.Post, "/v1/email/auth_templates/passcode/test", admin, project);
        request.Headers.Add("Orvano-Dry-Run", "true");

        var body = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal(JsonValueKind.Null, body.GetProperty("result").GetProperty("sent_at").ValueKind);
        Assert.Equal(Email, body.GetProperty("result").GetProperty("to").GetString(), ignoreCase: true);
        await Task.Delay(300, Cancel);
        Assert.Equal(before, (await mailpit.Mailpit.Client.MessagesAsync(Cancel)).Count);
    }
}
