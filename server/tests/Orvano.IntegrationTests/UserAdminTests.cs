using System.Buffers.Text;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Labels, the user body, the twins and the users list (spec 0027, AC-1 to AC-4, AC-11, AC-15).</summary>
public sealed class UserAdminTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-3, AC-4, AC-11
    [Fact]
    public async Task A_key_sets_labels_and_the_next_request_sees_them_before_any_refresh_and_the_refreshed_token_carries_them()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        Assert.Empty(TokenLabels(user.AccessToken));

        var body = await JsonAsync(await client.UpdateUserAsync(key, project, user.UserId, new { labels = L("pro", "admin", "pro") }, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["admin", "pro"], body.GetProperty("labels").EnumerateArray().Select(e => e.GetString()));

        // The old token still says [], but the claims Orvano acts on come from the row.
        var claims = await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/test/users/claims", user.AccessToken, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(user.UserId, claims.GetProperty("sub").GetString());
        Assert.Equal(user.SessionId, claims.GetProperty("sid").GetString());
        Assert.Equal(["admin", "pro"], claims.GetProperty("labels").EnumerateArray().Select(e => e.GetString()));

        var refreshed = await JsonAsync(await client.SendAsync(Refresh(project, user.RefreshToken), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["admin", "pro"], TokenLabels(refreshed.GetProperty("access_token").GetString()!));

        // One user.updated with the key as actor, and its audit row with the labels before and after.
        var payload = JsonDocument.Parse((await ColumnAsync(owner, "SELECT payload::text FROM core.outbox_events WHERE type = 'user.updated' AND actor_type = 'api_key'", Cancel)).Single()).RootElement;
        Assert.Equal(["labels"], payload.GetProperty("changed").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["admin", "pro"], payload.GetProperty("labels").EnumerateArray().Select(e => e.GetString()));
        Assert.False(payload.GetProperty("blocked").GetBoolean());
        var diff = JsonDocument.Parse((await ColumnAsync(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'user.updated'", Cancel)).Single()).RootElement;
        Assert.Empty(diff.GetProperty("before").GetProperty("labels").EnumerateArray());
        Assert.Equal(2, diff.GetProperty("after").GetProperty("labels").GetArrayLength());

        // The same set again changes nothing and writes nothing; [] clears them.
        await JsonAsync(await client.UpdateUserAsync(key, project, user.UserId, new { labels = L("pro", "admin") }, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user.updated'", Cancel));
        var cleared = await JsonAsync(await client.UpdateUserAsync(key, project, user.UserId, new { labels = Array.Empty<string>() }, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Empty(cleared.GetProperty("labels").EnumerateArray());
    }

    // covers: AC-3, AC-4
    [Fact]
    public async Task Each_bad_label_list_is_refused_with_its_code_and_writes_nothing()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.CreateUserIdAsync(key, project, Cancel);

        async Task<string> CodeOf(object body)
        {
            var problem = await ApiTestHost.ProblemAsync(await client.UpdateUserAsync(key, project, user, body, Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
            var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
            Assert.Equal("labels", error.GetProperty("field").GetString());
            return error.GetProperty("code").GetString()!;
        }

        Assert.Equal("invalid_label", await CodeOf(new { labels = L("Pro") }));
        Assert.Equal("invalid_label", await CodeOf(new { labels = L("a b") }));
        Assert.Equal("too_many_labels", await CodeOf(new { labels = Enumerable.Range(0, 21).Select(i => $"l{i}").ToArray() }));
        // Off contract on purpose: a null list and an unknown field.
        await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(WithKey(HttpMethod.Patch, $"/v1/users/{user}", key, project, new { labels = (string[]?)null })), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(WithKey(HttpMethod.Patch, $"/v1/users/{user}", key, project, new { role = "admin" })), Cancel),
            HttpStatusCode.BadRequest, "request.unknown_field");

        // user.create refuses the same way, and an unknown user answers 404 before anything else.
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Post, "/v1/users", key, project, new { labels = L("Pro") }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        await ApiTestHost.ProblemAsync(await client.UpdateUserAsync(key, project, UserId.New().ToString(), new { labels = L("pro") }, Cancel),
            HttpStatusCode.NotFound, "user.not_found");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user.updated'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
    }

    // covers: AC-2, AC-3, AC-16
    [Fact]
    public async Task The_management_twins_read_and_change_the_same_user_and_a_viewer_reads_only()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.CreateUserIdAsync(key, project, Cancel, "ada@example.com");
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);

        var read = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/auth/users/{user}", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("ada@example.com", read.GetProperty("email").GetString());
        Assert.False(read.GetProperty("blocked").GetBoolean());
        Assert.Equal(JsonValueKind.Null, read.GetProperty("blocked_at").ValueKind);
        Assert.Equal(JsonValueKind.Null, read.GetProperty("last_sign_in_at").ValueKind);
        Assert.Equal(JsonValueKind.Null, read.GetProperty("password_changed_at").ValueKind);

        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/auth/users/{user}", viewer, project, new { labels = L("pro") }), Cancel),
            HttpStatusCode.Forbidden, "auth.role_required");
        var changed = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/auth/users/{user}", admin, project, new { labels = L("pro") }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal(["pro"], changed.GetProperty("labels").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user.updated' AND actor_type = 'account'", Cancel));

        // A console session on the server twin, and a key on the management twin, are refused.
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/users/{user}", admin, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, $"/v1/auth/users/{user}", key, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/auth/users/{UserId.New()}", viewer, project), Cancel),
            HttpStatusCode.NotFound, "user.not_found");
    }

    // covers: AC-2, AC-4, AC-15
    [Fact]
    public async Task Create_takes_labels_and_every_session_start_sets_last_sign_in_without_moving_updated_at_but_refresh_does_not()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var created = await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Post, "/v1/users", key, project, new { labels = L("pro", "beta", "pro") }), Cancel),
            HttpStatusCode.Created, Cancel);
        Assert.Equal(["beta", "pro"], created.GetProperty("labels").EnumerateArray().Select(e => e.GetString()));
        var diff = JsonDocument.Parse((await ColumnAsync(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'user.created'", Cancel)).Single()).RootElement;
        Assert.Equal(2, diff.GetProperty("after").GetProperty("labels").GetArrayLength());
        var user = created.GetProperty("id").GetString()!;

        clock.Advance(TimeSpan.FromMinutes(5));
        var tokens = await client.StartSessionAsync(key, project, user, Cancel);
        Assert.Equal(["beta", "pro"], TokenLabels(tokens.GetProperty("access_token").GetString()!));
        var signedIn = tokens.GetProperty("user");
        Assert.Equal(clock.GetUtcNow(), signedIn.GetProperty("last_sign_in_at").GetDateTimeOffset());
        Assert.Equal(created.GetProperty("updated_at").GetDateTimeOffset(), signedIn.GetProperty("updated_at").GetDateTimeOffset());

        clock.Advance(TimeSpan.FromMinutes(5));
        var refreshed = await JsonAsync(await client.SendAsync(Refresh(project, tokens.GetProperty("refresh_token").GetString()), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(clock.GetUtcNow() - TimeSpan.FromMinutes(5), refreshed.GetProperty("user").GetProperty("last_sign_in_at").GetDateTimeOffset());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user.updated'", Cancel));
    }

    // covers: AC-1
    [Fact]
    public async Task The_list_finds_by_id_by_an_escaped_email_part_by_label_and_by_blocked_and_a_cursor_walk_returns_each_user_once()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (other, otherKey) = await client.ProjectWithKeyAsync(admin, Cancel, "Other");
        var ids = new List<string>();
        foreach (var email in L("ada@example.com", "grace_h@example.com", "100%real@example.com", "linus@example.org"))
        {
            ids.Add(await client.CreateUserIdAsync(key, project, Cancel, email));
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        ids.Add(await client.CreateUserIdAsync(key, project, Cancel));
        var stranger = await client.CreateUserIdAsync(otherKey, other, Cancel, "ada@example.com");
        await JsonAsync(await client.UpdateUserAsync(key, project, ids[0], new { labels = L("pro") }, Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.UpdateUserAsync(key, project, ids[3], new { labels = L("pro", "admin"), blocked = true }, Cancel), HttpStatusCode.OK, Cancel);

        async Task<List<string>> Ids(string query)
        {
            var page = await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/users" + query, key, project), Cancel), HttpStatusCode.OK, Cancel);
            return [.. page.GetProperty("data").EnumerateArray().Select(u => u.GetProperty("id").GetString()!)];
        }

        Assert.Equal(Enumerable.Reverse(ids), await Ids(""));
        Assert.Equal([ids[1]], await Ids($"?search={ids[1]}"));
        Assert.Empty(await Ids($"?search={stranger}"));
        Assert.Equal([ids[1]], await Ids("?search=GRACE_"));
        Assert.Equal([ids[2]], await Ids("?search=" + Uri.EscapeDataString("100%")));
        Assert.Empty(await Ids("?search=" + Uri.EscapeDataString("_h%r")));
        Assert.Equal([ids[3], ids[1], ids[0]], (await Ids("?search=example")).Where(id => id != ids[2]));
        Assert.Equal([ids[3], ids[0]], await Ids("?label=pro"));
        Assert.Equal([ids[3]], await Ids("?label=pro&blocked=true"));
        Assert.Equal([ids[0]], await Ids("?label=pro&blocked=false"));
        Assert.Equal(Enumerable.Reverse(ids), await Ids("?search=%20%20"));

        // Two at a time, each user once, and the identities come along.
        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/users?limit=2" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), key, project), Cancel),
                HttpStatusCode.OK, Cancel);
            Assert.All(page.GetProperty("data").EnumerateArray(), u => Assert.Equal(JsonValueKind.Array, u.GetProperty("identities").ValueKind));
            seen.AddRange(page.GetProperty("data").EnumerateArray().Select(u => u.GetProperty("id").GetString()!));
            cursor = page.GetProperty("next_cursor").GetString();
        }
        while (cursor is not null);
        Assert.Equal(Enumerable.Reverse(ids), seen);

        // The management twin answers the same list to a viewer; bad filters answer 400.
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        var managed = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/auth/users?label=pro", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(2, managed.GetProperty("data").GetArrayLength());
        foreach (var query in L("?blocked=yes", "?label=Pro", "?search=" + new string('a', 255)))
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/users" + query, key, project), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        }
    }

    /// <summary>A label list for a request body.</summary>
    internal static string[] L(params string[] labels) => labels;

    /// <summary>The <c>labels</c> claim of an access token.</summary>
    internal static List<string> TokenLabels(string accessToken)
    {
        var claims = JsonNode.Parse(Base64Url.DecodeFromChars(accessToken.Split('.')[1]))!.AsObject();
        return [.. claims["labels"]!.AsArray().Select(label => (string)label!)];
    }
}
