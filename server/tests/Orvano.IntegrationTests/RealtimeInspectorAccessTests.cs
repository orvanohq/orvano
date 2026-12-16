using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CliTestSupport;
using static Orvano.IntegrationTests.InspectorTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0050, AC-9 to AC-11 (Beta): who may use the inspector, what it never shows, and that reading it is silent.</summary>
public sealed class RealtimeInspectorAccessTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-3, AC-9
    [Fact]
    public async Task Only_developers_and_admins_inspect_and_the_role_is_read_on_every_read()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["users"]));
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel, email: "viewer@example.com");
        var (developerMember, developer) = await host.JoinAsync(admin, "developer", Cancel, email: "developer@example.com");
        var (leaverMember, leaver) = await host.JoinAsync(admin, "developer", Cancel, email: "leaver@example.com");
        var cursor = await client.OpenInspectorAsync(developer, project);
        var leaverCursor = await client.OpenInspectorAsync(leaver, project);

        // A viewer may do neither, even with a developer's live cursor.
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, OpenPath, viewer, project), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ApiTestHost.ProblemAsync(await client.SendAsync(ReadRequest(viewer, project, cursor), Cancel), HttpStatusCode.Forbidden, "auth.role_required");

        // A project outside the organization does not exist for anyone.
        var nowhere = ProjectId.New().ToString();
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, OpenPath, developer, nowhere), Cancel), HttpStatusCode.NotFound, "project.not_found");

        // Not the console's surface, or no caller at all.
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Post, OpenPath, key, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, ReadUri(cursor), key, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        var user = await client.SignedInUserAsync(key, project, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, ReadUri(cursor), user.AccessToken, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["admin"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(AsAgent(HttpMethod.Post, OpenPath, agent, project), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(AsAgent(HttpMethod.Get, ReadUri(cursor), agent, project), Cancel)).StatusCode);
        var anonymous = new HttpRequestMessage(HttpMethod.Get, ReadUri(cursor));
        anonymous.Headers.Add("Orvano-Project", project);
        await ApiTestHost.ProblemAsync(await client.SendAsync(anonymous, Cancel), HttpStatusCode.Unauthorized, "auth.required");

        // A session needs the CSRF header to start one.
        var noCsrf = Request(HttpMethod.Post, OpenPath, developer, csrf: false);
        noCsrf.Headers.Add("Orvano-Project", project);
        await ApiTestHost.ProblemAsync(await client.SendAsync(noCsrf, Cancel), HttpStatusCode.Forbidden, "auth.csrf_failed");

        // A CLI login is the same account: the console's cursor works for it, and its own works for the console.
        var cli = await client.CliLoginAsync(developer, Cancel);
        await JsonAsync(await client.SendAsync(WithCli(HttpMethod.Get, ReadUri(cursor), cli.Token, project: project), Cancel), HttpStatusCode.OK, Cancel);
        var cliOpened = await JsonAsync(await client.SendAsync(WithCli(HttpMethod.Post, OpenPath, cli.Token, project: project), Cancel), HttpStatusCode.OK, Cancel);
        await client.ReadInspectorAsync(developer, project, cliOpened.GetProperty("cursor").GetString()!);

        // Demoted or removed between reads: refused on the next read, cursor in hand.
        await client.ReadInspectorAsync(developer, project, cursor);
        await JsonAsync(await client.SendAsync(Request(HttpMethod.Patch, $"/v1/members/{developerMember}", admin, new { role = "viewer" }), Cancel), HttpStatusCode.OK, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(ReadRequest(developer, project, cursor), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await client.ReadInspectorAsync(leaver, project, leaverCursor);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/members/{leaverMember}", admin), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(ReadRequest(leaver, project, leaverCursor), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");

        // Three starts got through: the developer's, the leaver's and the CLI login's.
        Assert.Equal(3, (await InspectorAuditsAsync(owner, project)).Count);
    }

    // covers: AC-3, AC-11
    [Fact]
    public async Task A_dry_run_start_writes_nothing_and_reads_are_silent()
    {
        var measured = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name.StartsWith("orvano.realtime.inspector.", StringComparison.Ordinal))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            measured.Add(instrument.Name + " " + value + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.Start();

        // The levels a deployment runs with (appsettings.json), with Orvano's own lines at Debug.
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Logging:LogLevel:Default"] = "Debug",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
            ["Logging:LogLevel:Npgsql"] = "Warning",
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["users"]));
        await host.StartRealtimeAsync();

        var dry = InProject(HttpMethod.Post, OpenPath, admin, project);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var dryOpened = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(dryOpened.GetProperty("dry_run").GetBoolean());
        Assert.Equal(JsonValueKind.Null, dryOpened.GetProperty("result").GetProperty("cursor").ValueKind);
        Assert.Empty(dryOpened.GetProperty("effects").GetProperty("events").EnumerateArray());
        Assert.Empty(await InspectorAuditsAsync(owner, project));

        var cursor = await client.OpenInspectorAsync(admin, project);
        await client.RowsJsonAsync(RowsTestSupport.Rows(HttpMethod.Post, "notes", key, project, new { title = "metric-row-value" }), HttpStatusCode.Created);
        await host.DeliverAsync();

        var superuser = postgres.SuperuserFor(owner);
        const string Writes = "SELECT (SELECT count(*) FROM core.outbox_events) + (SELECT count(*) FROM core.audit_events) + (SELECT count(*) FROM core.idempotency_keys)";
        var before = await TenancyTestHelpers.ScalarAsync<long>(superuser, Writes, Cancel);
        var (events, next) = await client.ReadAllAsync(admin, project, cursor, "channel=db.default.notes");
        Assert.Single(events);
        await client.ReadInspectorAsync(admin, project, next);
        await ApiTestHost.ProblemAsync(await client.SendAsync(ReadRequest(admin, project, "ins_nope"), Cancel), HttpStatusCode.BadRequest, "realtime.inspector_cursor_invalid");
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/realtime/stats", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(before, await TenancyTestHelpers.ScalarAsync<long>(superuser, Writes, Cancel));

        Assert.Contains("orvano.realtime.inspector.reads 1 outcome=ok", measured);
        Assert.Contains("orvano.realtime.inspector.reads 1 outcome=invalid", measured);
        Assert.Contains("orvano.realtime.inspector.events 1", measured);
        Assert.DoesNotContain(measured, m => m.Contains("ins_", StringComparison.Ordinal) || m.Contains("metric-row-value", StringComparison.Ordinal) || m.Contains("db.default.notes", StringComparison.Ordinal));
        var logs = host.Logs.AllText;
        Assert.False(logs.Contains(cursor, StringComparison.Ordinal), "A log line holds a cursor.");
        Assert.False(logs.Contains(next, StringComparison.Ordinal), "A log line holds a cursor.");
        Assert.False(logs.Contains("metric-row-value", StringComparison.Ordinal), "A log line holds a row value.");
        Assert.False(logs.Contains("channel=db.default.notes", StringComparison.Ordinal), "A log line holds a filter.");
    }

    // covers: AC-10
    [Fact]
    [Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
    public async Task Another_projects_events_never_show_and_events_carry_no_actor_old_owner_or_session()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var rules = SetRules("notes", read: ["owner"], create: ["users"], update: ["owner"], delete: ["owner"]);
        var (x, xKey) = await client.NotesProjectAsync(admin, rules, "X");
        var (y, yKey) = await client.NotesProjectAsync(admin, rules, "Y");
        await client.CreateBucketAsync(admin, x, new { name = "photos" });
        await client.CreateBucketAsync(admin, y, new { name = "photos" });

        var (_, xFiles) = await client.CreateKeyAsync(admin, x, Cancel, [ApiScopes.StorageRead, ApiScopes.StorageWrite, ApiScopes.AuthRead, ApiScopes.AuthWrite]);
        var (_, yFiles) = await client.CreateKeyAsync(admin, y, Cancel, [ApiScopes.StorageRead, ApiScopes.StorageWrite, ApiScopes.AuthRead, ApiScopes.AuthWrite]);
        await host.StartRealtimeAsync();
        var cursor = await client.OpenInspectorAsync(admin, x);

        foreach (var (project, key, files) in new[] { (x, xKey, xFiles), (y, yKey, yFiles) })
        {
            var user = await client.SignedInUserAsync(key, project, Cancel);
            var row = await client.InsertAsync(user.AccessToken, project, "notes", new { title = project == x ? "in x" : "in y" });
            var id = row.GetProperty("id").GetString()!;
            await client.RowsJsonAsync(RowsTestSupport.Rows(HttpMethod.Patch, $"notes/{id}", user.AccessToken, project, new { title = "changed" }));
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(RowsTestSupport.Rows(HttpMethod.Delete, $"notes/{id}", user.AccessToken, project), Cancel)).StatusCode);
            var file = await client.UploadAsync(files, project, Png, name: "cat.png", ownerId: user.UserId);
            await JsonAsync(await client.SendAsync(Files(HttpMethod.Patch, $"photos/files/{file.GetProperty("id").GetString()}", files, project, new { owner_id = (string?)null }), Cancel),
                HttpStatusCode.OK, Cancel);
            await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/realtime/room_rules", admin, project, new { prefix = "chat" }), Cancel), HttpStatusCode.Created, Cancel);
        }

        await host.DeliverAsync();

        var (events, _) = await client.ReadAllAsync(admin, x, cursor);
        Assert.Equal(["user_session.created", "db.row.created", "db.row.updated", "db.row.deleted", "storage.file.created", "storage.file.updated"], TypesOf(events));
        var text = string.Join('\n', events.Select(e => e.GetRawText()));
        Assert.DoesNotContain("in y", text, StringComparison.Ordinal);
        Assert.DoesNotContain(y, text, StringComparison.Ordinal);
        foreach (var e in events)
        {
            Assert.False(e.TryGetProperty("actor", out _));
            Assert.False(e.GetProperty("data").TryGetProperty("old_owner_id", out _));
            Assert.False(e.GetProperty("data").TryGetProperty("session_id", out _));
        }

        var deleted = events[3].GetProperty("data");
        Assert.False(deleted.TryGetProperty("row", out var deletedRow) && deletedRow.TryGetProperty("title", out _));
    }
}
