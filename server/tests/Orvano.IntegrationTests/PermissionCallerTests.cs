using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The caller matrix of spec 0030: guests, agents, keys and members, the guest mark, and the metric (AC-7, AC-8, AC-10, AC-16).</summary>
public sealed class PermissionCallerTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object OwnerNotes = SetRules("notes", read: ["owner"], create: ["users"], update: ["owner"], delete: ["owner"]);

    // covers: AC-8, AC-9 (guests)
    [Fact]
    public async Task A_guest_runs_under_rules_in_the_headers_project()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, OwnerNotes);
        await client.CreatedRowAsync(key, project, "owned", Uuid((await client.SignedInUserAsync(key, project, Cancel)).UserId));
        await client.CreatedRowAsync(key, project, "public");

        var caller = await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/rows/notes/caller", null, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("guest", caller.GetProperty("kind").GetString());
        Assert.False(caller.GetProperty("bypass").GetBoolean());

        Assert.Empty(await client.TitlesAsync(null, project));
        await ProblemAsync(await client.SendAsync(CreateRow(null, project, "spam"), Cancel), HttpStatusCode.Forbidden, "test.rls_refused");

        await client.MigrateAsync(admin, project, SetRules("notes", read: ["guests"], create: ["guests"]));
        Assert.Equal(["owned", "public"], await client.TitlesAsync(null, project));
        await client.CreatedRowAsync(null, project, "from a guest");
        await ProblemAsync(await client.SendAsync(CreateRow(null, project, "claimed", Uuid((await client.SignedInUserAsync(key, project, Cancel)).UserId)), Cancel),
            HttpStatusCode.Forbidden, "test.rls_refused");

        // A signed in user is not a guest.
        var user = await client.SignedInUserAsync(key, project, Cancel);
        Assert.Empty(await client.TitlesAsync(user.AccessToken, project));
    }

    // covers: AC-8 (refusals)
    [Fact]
    public async Task A_guest_needs_a_real_project_and_a_sent_credential_is_never_downgraded()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        var (other, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]), "Other");
        var user = await client.SignedInUserAsync(key, project, Cancel);

        await ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/rows/notes", null, null), Cancel), HttpStatusCode.BadRequest, "project.required");
        await ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/rows/notes", null, Orvano.Wire.Ids.ProjectId.New().ToString()), Cancel), HttpStatusCode.NotFound, "project.not_found");

        var badToken = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/rows/notes", "not-a-token", project), Cancel);
        Assert.Equal(HttpStatusCode.Unauthorized, badToken.StatusCode);
        var badKey = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/rows/notes", "ork_" + new string('0', 48), project), Cancel);
        Assert.Equal(HttpStatusCode.Unauthorized, badKey.StatusCode);

        // A's token with another project's header is refused before any SQL runs.
        await ProblemAsync(await client.SendAsync(ListRows(user.AccessToken, other), Cancel), HttpStatusCode.Forbidden, "project.mismatch");

        // The console cookie is never read: the request runs as a guest, not as the admin.
        var withCookie = Request(HttpMethod.Get, "/v1/test/rows/notes/caller", admin);
        withCookie.Headers.TryAddWithoutValidation(Orvano.Wire.Api.ApiHeaders.Project, project);
        var caller = await JsonAsync(await client.SendAsync(withCookie, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("guest", caller.GetProperty("kind").GetString());
    }

    // covers: AC-10
    [Fact]
    public async Task Keys_members_and_admin_agents_bypass_and_other_agents_match_like_guests()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, OwnerNotes);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var a1 = await client.CreatedRowAsync(a.AccessToken, project, "a1", Uuid(a.UserId));
        await client.CreatedRowAsync(key, project, "nobody's");

        // A server key reads and changes every row, and may move one to another owner.
        Assert.Equal(["a1", "nobody's"], await client.TitlesAsync(key, project));
        Assert.Equal(1, await client.CountAsync(UpdateRow(key, project, a1, new { owner_id = (string?)null, title = "moved" })));

        // A member, through a management endpoint: viewers read, developers change.
        var members = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/test/member_rows/notes", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(2, members.GetProperty("rows").GetArrayLength());
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        Assert.Equal(2, (await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/test/member_rows/notes", viewer, project), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("rows").GetArrayLength());
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/test/member_rows/notes/{a1}", viewer, project, new { title = "no" }), Cancel),
            HttpStatusCode.Forbidden, "auth.role_required");
        Assert.Equal(1, (await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/test/member_rows/notes/{a1}", admin, project, new { title = "edited" }), Cancel),
            HttpStatusCode.OK, Cancel)).GetProperty("count").GetInt32());

        // An agent without admin sees what a guest sees; with admin, everything.
        Assert.Empty(await client.TitlesAsync(null, project));
        Assert.Empty(await AgentTitlesAsync(client, project, scopes: "database.read"));
        Assert.Equal(["edited", "nobody's"], await AgentTitlesAsync(client, project, scopes: "admin,database.read"));
        await client.MigrateAsync(admin, project, SetRules("notes", read: ["guests"]));
        Assert.Equal(["edited", "nobody's"], await AgentTitlesAsync(client, project, scopes: "database.read"));
    }

    // covers: AC-7 (a caller that may not run tenant SQL), AC-16 (the metric)
    [Fact]
    public async Task System_callers_never_open_a_transaction_and_each_begin_is_counted()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));

        var measured = new ConcurrentBag<(string Access, string Caller)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == "Orvano.Permissions" && instrument.Name == "orvano.permissions.transactions")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? access = null, caller = null;
            foreach (var tag in tags)
            {
                access = tag.Key == "access" ? tag.Value as string : access;
                caller = tag.Key == "caller" ? tag.Value as string : caller;
            }

            measured.Add((access!, caller!));
        });
        listener.Start();

        await client.TitlesAsync(null, project);
        await client.TitlesAsync(key, project);
        Assert.Contains(("rules", "guest"), measured);
        Assert.Contains(("bypass", "api_key"), measured);

        var system = new HttpRequestMessage(HttpMethod.Get, "/v1/test/rows/notes");
        system.Headers.Add(ActorHeader, "system");
        system.Headers.Add(ApiTestHost.ProjectHeader, project);
        var refused = await client.SendAsync(system, Cancel);
        Assert.Equal(HttpStatusCode.InternalServerError, refused.StatusCode);
    }

    private static async Task<List<string>> AgentTitlesAsync(HttpClient client, string project, string scopes)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/v1/test/rows/notes");
        request.Headers.Add(ActorHeader, $"agent:{Guid.CreateVersion7()}");
        request.Headers.Add(ApiTestHost.ProjectHeader, project);
        // Spec 0033: an agent always carries its scopes; Authorize refuses one without them.
        request.Headers.Add(ScopesHeader, scopes);

        var body = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);
        return [.. body.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("title").GetString()!).Order(StringComparer.Ordinal)];
    }
}
