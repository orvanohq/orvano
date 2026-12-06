using System.Net;
using System.Text.Json;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Email.Smtp;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The instance's SMTP settings: read, save, check and remove (spec 0017, AC-1, AC-2, AC-5, AC-6).</summary>
public sealed class SmtpSettingsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object FirstSave = new
    {
        host = "smtp.example.com",
        port = 587,
        security = "starttls",
        username = "mailer",
        password = "s3cret-smtp-password",
        from_address = "auth@example.com",
        from_name = "Acme",
    };

    [Fact]
    public async Task Before_a_save_the_settings_read_as_not_configured()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        var body = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/email/smtp", admin), Cancel), HttpStatusCode.OK, Cancel);

        Assert.False(body.GetProperty("configured").GetBoolean());
        Assert.False(body.GetProperty("has_password").GetBoolean());
        foreach (var field in new[] { "host", "port", "security", "username", "from_address", "from_name", "updated_at" })
        {
            Assert.Equal(JsonValueKind.Null, body.GetProperty(field).ValueKind);
        }
    }

    [Fact]
    public async Task The_first_save_stores_the_password_protected_and_answers_without_it()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        var body = await client.SaveSmtpAsync(admin, FirstSave, Cancel);

        Assert.True(body.GetProperty("configured").GetBoolean());
        Assert.Equal("smtp.example.com", body.GetProperty("host").GetString());
        Assert.Equal(587, body.GetProperty("port").GetInt32());
        Assert.Equal("starttls", body.GetProperty("security").GetString());
        Assert.Equal("mailer", body.GetProperty("username").GetString());
        Assert.True(body.GetProperty("has_password").GetBoolean());
        Assert.Equal("auth@example.com", body.GetProperty("from_address").GetString());
        Assert.Equal("Acme", body.GetProperty("from_name").GetString());
        Assert.False(body.TryGetProperty("password", out _));

        // The column holds spec 0009 output that opens with the purpose, never the text.
        var stored = await ScalarAsync<byte[]>(owner, "SELECT password FROM email.smtp_settings", Cancel);
        Assert.NotNull(stored);
        Assert.DoesNotContain("s3cret-smtp-password", System.Text.Encoding.UTF8.GetString(stored), StringComparison.Ordinal);
        Assert.Equal("s3cret-smtp-password", await host.UnprotectAsync(SecretScope.Instance, stored, context: SmtpSettings.PasswordContext, purpose: SmtpSettings.PasswordPurpose));

        // One event and its audit row, neither with the password.
        Assert.Equal(["smtp.example.com:587:starttls:true"], await ColumnAsync(owner,
            "SELECT (payload->>'host') || ':' || (payload->>'port') || ':' || (payload->>'security') || ':' || (payload->>'has_password') FROM core.outbox_events WHERE type = 'smtp_settings.updated'", Cancel));
        Assert.Equal(["null|smtp.example.com"], await ColumnAsync(owner,
            "SELECT coalesce(diff->>'before', 'null') || '|' || (diff->'after'->>'host') FROM core.audit_events WHERE action = 'smtp_settings.updated'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE payload::text LIKE '%s3cret%'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE coalesce(diff::text, '') LIKE '%s3cret%'", Cancel));
        Assert.DoesNotContain(host.Logs.Entries, e => e.Message.Contains("s3cret", StringComparison.Ordinal));

        var read = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/email/smtp", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(body.GetRawText(), read.GetRawText());
    }

    [Fact]
    public async Task A_first_save_without_its_four_fields_names_each_one()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        var problem = await ProblemAsync(await client.SendAsync(Request(HttpMethod.Patch, "/v1/email/smtp", admin, new { from_name = "Acme" }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");

        Assert.Equal(["from_address", "host", "port", "security"], Fields(problem));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.smtp_settings", Cancel));
    }

    [Fact]
    public async Task A_later_save_changes_only_what_it_sends_and_keeps_replaces_or_removes_the_password()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, FirstSave, Cancel);
        var first = await ScalarAsync<byte[]>(owner, "SELECT password FROM email.smtp_settings", Cancel);

        // Absent keeps the password.
        var renamed = await client.SaveSmtpAsync(admin, new { from_name = "Acme Mail" }, Cancel);
        Assert.Equal("Acme Mail", renamed.GetProperty("from_name").GetString());
        Assert.Equal("smtp.example.com", renamed.GetProperty("host").GetString());
        Assert.True(renamed.GetProperty("has_password").GetBoolean());
        Assert.Equal(first, await ScalarAsync<byte[]>(owner, "SELECT password FROM email.smtp_settings", Cancel));

        // A value replaces it.
        await client.SaveSmtpAsync(admin, new { password = "another-password" }, Cancel);
        var second = await ScalarAsync<byte[]>(owner, "SELECT password FROM email.smtp_settings", Cancel);
        Assert.Equal("another-password", await host.UnprotectAsync(SecretScope.Instance, second!, context: SmtpSettings.PasswordContext, purpose: SmtpSettings.PasswordPurpose));

        // Null removes it, with the username it pairs with.
        var cleared = await client.SaveSmtpAsync(admin, new { username = (string?)null, password = (string?)null }, Cancel);
        Assert.False(cleared.GetProperty("has_password").GetBoolean());
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("username").ValueKind);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.smtp_settings WHERE password IS NULL AND username IS NULL", Cancel));

        Assert.Equal(["from_address,from_name,host,password,port,security,username", "from_name", "password", "password,username"], await ColumnAsync(owner,
            "SELECT (SELECT string_agg(value, ',' ORDER BY value) FROM jsonb_array_elements_text(payload->'changed')) FROM core.outbox_events WHERE type = 'smtp_settings.updated' ORDER BY seq", Cancel));
    }

    [Fact]
    public async Task A_save_that_changes_nothing_writes_no_event_and_an_empty_save_is_refused()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, FirstSave, Cancel);

        var same = await client.SaveSmtpAsync(admin, new { host = "smtp.example.com", port = 587 }, Cancel);
        Assert.Equal("smtp.example.com", same.GetProperty("host").GetString());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'smtp_settings.updated'", Cancel));

        await ProblemAsync(await client.SendAsync(Request(HttpMethod.Patch, "/v1/email/smtp", admin, new { }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
    }

    [Theory]
    [InlineData("""{"host":"https://smtp.example.com"}""", "host")]
    [InlineData("""{"host":"smtp.example.com:587"}""", "host")]
    [InlineData("""{"host":"smtp example.com"}""", "host")]
    [InlineData("""{"host":null}""", "host")]
    [InlineData("""{"port":0}""", "port")]
    [InlineData("""{"port":65536}""", "port")]
    [InlineData("""{"security":"ssl"}""", "security")]
    [InlineData("""{"from_address":"not-an-address"}""", "from_address")]
    [InlineData("""{"from_name":"Bad\u0007Name"}""", "from_name")]
    [InlineData("""{"username":"bad\u0007name"}""", "username")]
    [InlineData("""{"username":null}""", "password")]
    [InlineData("""{"password":null}""", "username")]
    [InlineData("""{"security":"none"}""", "security")]
    public async Task Each_bad_field_and_each_bad_whole_is_refused_on_its_field(string json, string field)
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, FirstSave, Cancel);

        var request = Request(HttpMethod.Patch, "/v1/email/smtp", admin);
        request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        var problem = await ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.BadRequest, "request.validation_failed");

        Assert.Equal([field], Fields(problem));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'smtp_settings.updated'", Cancel));
    }

    [Fact]
    public async Task Removing_both_credentials_and_switching_to_none_together_is_fine()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await client.SaveSmtpAsync(admin, FirstSave, Cancel);

        var body = await client.SaveSmtpAsync(admin, new { security = "none", port = 25, username = (string?)null, password = (string?)null }, Cancel);

        Assert.Equal("none", body.GetProperty("security").GetString());
        Assert.False(body.GetProperty("has_password").GetBoolean());
    }

    [Fact]
    public async Task Delete_removes_the_row_with_one_event_and_delete_of_nothing_writes_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, "/v1/email/smtp", admin), Cancel)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'smtp_settings.deleted'", Cancel));

        await client.SaveSmtpAsync(admin, FirstSave, Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, "/v1/email/smtp", admin), Cancel)).StatusCode);

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.smtp_settings", Cancel));
        Assert.Equal(["smtp.example.com"], await ColumnAsync(owner, "SELECT payload->>'host' FROM core.outbox_events WHERE type = 'smtp_settings.deleted'", Cancel));
        Assert.Equal(["smtp.example.com|null"], await ColumnAsync(owner,
            "SELECT (diff->'before'->>'host') || '|' || coalesce(diff->>'after', 'null') FROM core.audit_events WHERE action = 'smtp_settings.deleted'", Cancel));
        var body = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/email/smtp", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(body.GetProperty("configured").GetBoolean());
    }

    [Fact]
    public async Task A_dry_run_save_changes_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        var request = Request(HttpMethod.Patch, "/v1/email/smtp", admin, FirstSave);
        request.Headers.Add("Orvano-Dry-Run", "true");
        var envelope = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);

        Assert.True(envelope.GetProperty("dry_run").GetBoolean());
        Assert.True(envelope.GetProperty("result").GetProperty("configured").GetBoolean());
        Assert.Equal("smtp_settings.updated", Assert.Single(envelope.GetProperty("effects").GetProperty("events").EnumerateArray()).GetProperty("type").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.smtp_settings", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'smtp_settings.updated'", Cancel));
    }

    [Theory]
    [InlineData("developer")]
    [InlineData("viewer")]
    public async Task Only_admins_reach_the_smtp_settings(string role)
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (_, member) = await host.JoinAsync(admin, role, Cancel);

        await ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/email/smtp", member), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await client.SendAsync(Request(HttpMethod.Patch, "/v1/email/smtp", member, FirstSave), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await client.SendAsync(Request(HttpMethod.Delete, "/v1/email/smtp", member), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await client.TestSmtpAsync(member, "x@example.com", Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/email/smtp", null), Cancel), HttpStatusCode.Unauthorized, "auth.required");
    }

    private static List<string> Fields(JsonElement problem) =>
        [.. problem.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("field").GetString()!).Order(StringComparer.Ordinal)];
}
