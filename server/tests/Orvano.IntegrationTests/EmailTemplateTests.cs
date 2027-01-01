using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Email templates (spec 0056, AC-1 to AC-4 and AC-17): create, list, get, update, delete, the limit and the test send.</summary>
public sealed class EmailTemplateTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object Shipped = new
    {
        key = "order-shipped",
        name = "Order shipped",
        description = "After the courier picks it up.",
        subject = "Order {{order_id}} from {{app_name}}",
        text = "Hi {{email}}, order {{order_id}} is on its way to {{city}}.",
        html = "<p>Hi {{email}}, order <b>{{order_id}}</b> is on its way.</p>",
    };

    // covers: AC-1, AC-2, AC-3
    [Fact]
    public async Task A_template_is_created_listed_read_updated_and_deleted_with_its_events()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel);

        var created = await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/templates", Shipped), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Matches("^tpl_[0-9a-hjkmnp-tv-z]{26}$", created.GetProperty("id").GetString());
        Assert.Equal(["city", "order_id"], created.GetProperty("variables").EnumerateArray().Select(v => v.GetString()));
        Assert.False(created.GetProperty("topic_only").GetBoolean());

        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/templates", Shipped), Cancel), HttpStatusCode.Conflict, "email.template_exists");

        // The console twin sees the same template; a list item has no bodies.
        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/email/templates", admin, project.Id), Cancel), HttpStatusCode.OK, Cancel);
        var item = Assert.Single(list.GetProperty("data").EnumerateArray());
        Assert.Equal("order-shipped", item.GetProperty("key").GetString());
        Assert.False(item.TryGetProperty("text", out _));
        Assert.False(item.TryGetProperty("html", out _));

        // A change that changes nothing answers 200 with no event; an empty one 400.
        await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Patch, "/v1/templates/order-shipped", new { name = "Order shipped" }), Cancel), HttpStatusCode.OK, Cancel);
        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Patch, "/v1/templates/order-shipped", new { }), Cancel), HttpStatusCode.BadRequest,
            "request.validation_failed");
        var updated = await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Patch, "/v1/templates/order-shipped",
            new { subject = "Leaving {{app_name}}: {{unsubscribe_url}}", html = (string?)null, description = (string?)null }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(updated.GetProperty("topic_only").GetBoolean());
        Assert.Equal(JsonValueKind.Null, updated.GetProperty("html").ValueKind);
        Assert.Equal(JsonValueKind.Null, updated.GetProperty("description").ValueKind);
        Assert.Equal(["city", "order_id"], updated.GetProperty("variables").EnumerateArray().Select(v => v.GetString()));

        var read = await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Get, "/v1/templates/order-shipped"), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(updated.GetRawText(), read.GetRawText());

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(project.Key(HttpMethod.Delete, "/v1/templates/order-shipped"), Cancel)).StatusCode);
        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Get, "/v1/templates/order-shipped"), Cancel), HttpStatusCode.NotFound, "email.template_not_found");
        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Delete, "/v1/templates/order-shipped"), Cancel), HttpStatusCode.NotFound, "email.template_not_found");

        Assert.Equal("email_template.created,email_template.updated,email_template.deleted",
            await ScalarAsync<string>(owner, "SELECT string_agg(type, ',' ORDER BY seq) FROM core.outbox_events WHERE type LIKE 'email_template.%'", Cancel));
        var changed = await ScalarAsync<string>(owner, "SELECT payload::text FROM core.outbox_events WHERE type = 'email_template.updated'", Cancel);
        Assert.Contains("\"subject\"", changed, StringComparison.Ordinal);
        Assert.DoesNotContain("Leaving", changed, StringComparison.Ordinal);
        Assert.Equal(3L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action LIKE 'email_template.%'", Cancel));
    }

    // covers: AC-1, AC-2, the field rules on create and on the merged template after a PATCH.
    [Fact]
    public async Task Bad_fields_and_bad_variable_names_are_refused_on_their_field()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel);

        async Task<string> Refused(object body, string field)
        {
            var problem = await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/templates", body), Cancel), HttpStatusCode.BadRequest,
                "request.validation_failed");
            Assert.Contains(problem.GetProperty("errors").EnumerateArray(), e => e.GetProperty("field").GetString() == field);
            return problem.GetRawText();
        }

        await Refused(new { key = "Bad Key", name = "N", subject = "S", text = "T" }, "key");
        await Refused(new { key = "k", name = "", subject = "S", text = "T" }, "name");
        await Refused(new { key = "k", name = "N", subject = "Two\nlines", text = "T" }, "subject");
        await Refused(new { key = "k", name = "N", subject = "S" }, "text");
        await Refused(new { key = "k", name = "N", subject = "S", text = "a\0b" }, "text");
        await Refused(new { key = "k", name = "N", subject = "S", text = $"{{{{{new string('a', 41)}}}}}" }, "text");
        var many = string.Concat(Enumerable.Range(0, 51).Select(i => $"{{{{v{(char)('a' + (i / 26))}{(char)('a' + (i % 26))}}}}} "));
        await Refused(new { key = "k", name = "N", subject = "S", text = many }, "text");

        // Not variables, so they stay as written and pass.
        var plain = await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/templates",
            new { key = "plain", name = "Plain", subject = "S", text = "{{order_id2}} {{OrderId}} {{order-id}}" }), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Empty(plain.GetProperty("variables").EnumerateArray());

        // A PATCH is checked on the whole template.
        var half = string.Concat(Enumerable.Range(0, 30).Select(i => $"{{{{s{(char)('a' + (i / 26))}{(char)('a' + (i % 26))}}}}} "));
        await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Patch, "/v1/templates/plain", new { text = half }), Cancel), HttpStatusCode.OK, Cancel);
        var other = string.Concat(Enumerable.Range(0, 30).Select(i => $"{{{{h{(char)('a' + (i / 26))}{(char)('a' + (i % 26))}}}}} "));
        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Patch, "/v1/templates/plain", new { html = other }), Cancel), HttpStatusCode.BadRequest,
            "request.validation_failed");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.templates", Cancel));
    }

    // covers: AC-1, the per project cap.
    [Fact]
    public async Task A_project_at_the_template_limit_is_refused()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Email:Templates:MaxPerProject"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel);

        foreach (var key in new[] { "one", "two" })
        {
            await JsonAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/templates", new { key, name = key, subject = "S", text = "T" }), Cancel),
                HttpStatusCode.Created, Cancel);
        }

        await ProblemAsync(await client.SendAsync(project.Key(HttpMethod.Post, "/v1/templates", new { key = "three", name = "Three", subject = "S", text = "T" }), Cancel),
            HttpStatusCode.Conflict, "email.template_limit_reached");
    }

    // covers: AC-4, the saved template goes to the caller, with sample values and [name] for a missing variable.
    [Fact]
    public async Task The_test_send_mails_the_caller_the_saved_template_with_sample_values()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel, "Bakery");
        var email = $"{Guid.NewGuid():N}@example.com";
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel, email);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/email/templates", developer, project.Id, Shipped), Cancel), HttpStatusCode.Created, Cancel);

        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/email/templates/order-shipped/test", developer, project.Id,
            new { variables = new { order_id = "1042" } }), Cancel), HttpStatusCode.Conflict, "email.smtp_not_configured");
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);

        // A dry run answers as if sent and sends nothing.
        var dry = InProject(HttpMethod.Post, "/v1/email/templates/order-shipped/test", developer, project.Id, new { variables = new { order_id = "1042" } });
        dry.Headers.Add("Orvano-Dry-Run", "true");
        await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0, await mailpit.Mailpit.Client.CountToAsync(email, Cancel));

        var body = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/email/templates/order-shipped/test", developer, project.Id,
            new { variables = new { order_id = "<1042>", unused = "dropped" } }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(email, body.GetProperty("to").GetString());
        var message = await mailpit.Mailpit.Client.SingleToAsync(email, Cancel);
        Assert.Equal("Order <1042> from Bakery", message.GetProperty("Subject").GetString());
        Assert.Contains($"Hi {email}, order <1042> is on its way to [city].", message.GetProperty("Text").GetString(), StringComparison.Ordinal);
        Assert.Contains("<b>&lt;1042&gt;</b>", message.GetProperty("HTML").GetString(), StringComparison.Ordinal);

        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/email/templates/nothing/test", developer, project.Id, new { }), Cancel),
            HttpStatusCode.NotFound, "email.template_not_found");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/email/templates/order-shipped/test", developer, project.Id,
            new { variables = new { email = "x" } }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.messages", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type LIKE 'email_template.test%'", Cancel));
    }

    // covers: AC-17, a viewer reads but cannot change; a key without email.write cannot change; a dry run writes nothing.
    [Fact]
    public async Task Viewers_and_read_keys_cannot_change_templates_and_a_dry_run_writes_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.EmailProjectAsync(admin, null, Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel, $"{Guid.NewGuid():N}@example.com");
        var (_, reader) = await client.CreateKeyAsync(admin, project.Id, Cancel, [Orvano.Wire.Api.ApiScopes.EmailRead]);

        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/email/templates", viewer, project.Id, Shipped), Cancel),
            HttpStatusCode.Forbidden, "auth.role_required");
        await ProblemAsync(await client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Post, "/v1/templates", reader, project.Id, Shipped), Cancel),
            HttpStatusCode.Forbidden, "auth.scope_required");
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/email/templates", viewer, project.Id), Cancel), HttpStatusCode.OK, Cancel);

        var dry = project.Key(HttpMethod.Post, "/v1/templates", Shipped);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.templates", Cancel));
    }
}
