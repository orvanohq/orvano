using System.Net;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0094: a database's name in row topics, webhook patterns and realtime channels (AC-15, AC-16, AC-18).</summary>
public sealed class DatabaseEventsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly string[] OldPattern = ["db.events.*"];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-15, AC-16, AC-18
    [Fact]
    public async Task A_row_of_another_database_reaches_its_own_pattern_and_channel_and_its_delete_ends_the_channel()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.ArmWebhooksAsync();
        await host.StartRealtimeAsync();
        var project = await client.CreateProjectIdAsync(admin, "Analytics", Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.DatabaseRead, ApiScopes.DatabaseWrite, ApiScopes.RealtimeRead]);
        await client.MigrateAsync(admin, project, Table("events", ("title", "text")));

        await using var analyticsHook = new WebhookReceiver();
        await using var defaultHook = new WebhookReceiver();
        await using var databasesHook = new WebhookReceiver();
        await client.CreateWebhookAsync(admin, project, analyticsHook.Url(), ["db.analytics.*.*"]);
        await client.CreateWebhookAsync(admin, project, defaultHook.Url(), ["db.default.*.*"]);
        await client.CreateWebhookAsync(admin, project, databasesHook.Url(), ["database.*"]);

        // A 3 part topic pattern of the old form matches no event any more.
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/webhooks", admin, project, new { url = analyticsHook.Url(), events = OldPattern }),
            Cancel), HttpStatusCode.UnprocessableEntity, "webhook.event_pattern_invalid");

        await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/databases", key, project, new { name = "analytics" }), Cancel), HttpStatusCode.Created, Cancel);
        await MigrateInAsync(client, admin, project, "analytics", Table("events", ("title", "text")));

        var (socket, _) = await host.SignedInAsync(project, key);
        await using var _s = socket;
        await socket.SubscribeAsync("analytics", "db.analytics.events");
        await socket.SubscribeAsync("default", "db.default.events");

        var row = await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/db/analytics/events", key, project, new { title = "opened" }), Cancel),
            HttpStatusCode.Created, Cancel);
        await host.DeliverAsync();

        var (subscriptions, message) = await socket.ExpectEventAsync();
        Assert.Equal(["analytics"], subscriptions);
        Assert.Equal(("db.row.created", "db.analytics.events.created"), (message.GetProperty("type").GetString(), message.GetProperty("topic").GetString()));
        var data = message.GetProperty("data");
        Assert.Equal(("analytics", "events", row.GetProperty("id").GetString()),
            (data.GetProperty("database").GetString(), data.GetProperty("table").GetString(), data.GetProperty("row").GetProperty("id").GetString()));
        Assert.StartsWith("dbs_", data.GetProperty("database_id").GetString(), StringComparison.Ordinal);
        await socket.ExpectNothingAsync();

        await host.DeliverWebhooksAsync(owner);
        var delivered = Assert.Single(analyticsHook.Requests);
        Assert.Equal(message.GetRawText(), delivered.Json.GetRawText());
        Assert.Empty(defaultHook.Requests);
        Assert.Equal(["database.created"], databasesHook.Requests.Select(r => r.Json.GetProperty("type").GetString()));

        // Deleting the database ends its channel only.
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/databases/analytics?confirm=analytics", key, project), Cancel)).StatusCode);
        await host.DeliverAsync();
        var gone = await socket.ExpectAsync("unsubscribed");
        Assert.Equal(("analytics", "realtime.channel_gone"), (gone.GetProperty("id").GetString(), gone.GetProperty("reason").GetString()));
        await socket.ExpectNothingAsync();

        await client.InsertAsync(key, project, "events", new { title = "still here" });
        await host.DeliverAsync();
        var (still, _) = await socket.ExpectEventAsync();
        Assert.Equal(["default"], still);

        await host.DeliverWebhooksAsync(owner);
        Assert.Equal(["database.created", "database.deleted"], databasesHook.Requests.Select(r => r.Json.GetProperty("type").GetString()));
        Assert.Single(defaultHook.Requests);
        Assert.Single(analyticsHook.Requests);
    }

    // covers: AC-18
    [Fact]
    public async Task A_resume_never_crosses_a_database_created_or_deleted()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.StartRealtimeAsync();
        var project = await client.CreateProjectIdAsync(admin, "Resume", Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.DatabaseRead, ApiScopes.DatabaseWrite, ApiScopes.RealtimeRead]);
        await client.MigrateAsync(admin, project, Table("notes", ("title", "text")));

        var (first, ready) = await host.SignedInAsync(project, key);
        await first.DisposeAsync();
        await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/databases", key, project, new { name = "shop" }), Cancel), HttpStatusCode.Created, Cancel);
        await client.InsertAsync(key, project, "notes", new { title = "after the create" });
        await host.DeliverAsync();

        string cursor;
        var (second, _) = await host.SignedInAsync(project, key);
        await using (second)
        {
            await second.ResumeAsync(ready.Cursor(), ("notes", "db.default.notes"));
            cursor = await second.ExpectResumedAsync("realtime.resume_changed");
        }

        Assert.Equal(HttpStatusCode.NoContent,
            (await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/databases/shop?confirm=shop", key, project), Cancel)).StatusCode);
        await client.InsertAsync(key, project, "notes", new { title = "after the delete" });
        await host.DeliverAsync();

        var (third, _) = await host.SignedInAsync(project, key);
        await using (third)
        {
            await third.ResumeAsync(cursor, ("notes", "db.default.notes"));
            await third.ExpectResumedAsync("realtime.resume_changed");
        }
    }

    private static async Task MigrateInAsync(HttpClient client, TestSession admin, string project, string database, IEnumerable<object> operations)
    {
        var plan = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/{database}/migrations", admin, project, new { operations = operations.ToArray() }), Cancel),
            HttpStatusCode.Created, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/{database}/migrations/{plan.GetProperty("id").GetString()}/apply", admin, project, new { }), Cancel),
            HttpStatusCode.OK, Cancel);
    }
}
