using System.Buffers.Text;
using System.Net;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0046, adversarial: a cursor works only for its own project and credential, and a replay never crosses a
/// change that would need a fetch, and never shows more than the caller may read now.
/// </summary>
public sealed class RealtimeResumeIsolationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object OwnerNotes = SetRules("notes", read: ["owner"], create: ["users"], update: ["owner"], delete: ["owner"]);

    private static readonly string[] Pro = ["pro"];

    private static readonly string[] ProAndBeta = ["pro", "beta"];

    private static readonly object AnyNotes = SetRules("notes", read: ["any"], create: ["users"], update: ["owner"], delete: ["owner"]);

    // covers: AC-5, AC-6
    [Fact]
    public async Task B_resuming_with_a_cursor_from_As_stream_gets_none_of_As_events()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, OwnerNotes);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        var b = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (asA, _) = await host.SignedInAsync(project, a.AccessToken);
        await asA.SubscribeAsync("notes", "db.default.notes");
        await client.InsertAsync(a.AccessToken, project, "notes", new { title = "a's first" });
        await host.DeliverAsync();
        var stolen = (await asA.ExpectAsync("event")).Cursor();
        await asA.DisposeAsync();
        await client.InsertAsync(a.AccessToken, project, "notes", new { title = "a's while away" });
        await client.InsertAsync(b.AccessToken, project, "notes", new { title = "b's while away" });
        await host.DeliverAsync();

        var (asB, _) = await host.SignedInAsync(project, b.AccessToken);
        await using (asB)
        {
            await asB.ResumeAsync(stolen, ("notes", "db.default.notes"));
            await asB.ExpectResumedAsync("realtime.resume_invalid");

            // Live: B gets its own rows, never A's.
            await client.InsertAsync(a.AccessToken, project, "notes", new { title = "a's live" });
            await client.InsertAsync(b.AccessToken, project, "notes", new { title = "b's live" });
            await host.DeliverAsync();
            Assert.Equal("b's live", await asB.ExpectTitleAsync());
            await asB.ExpectNothingAsync();
        }

        // A itself, under the owner rule, gets only its own row from the gap.
        var (asAAgain, _) = await host.SignedInAsync(project, a.AccessToken);
        await using (asAAgain)
        {
            await asAAgain.ResumeAsync(stolen, ("notes", "db.default.notes"));
            Assert.Equal("a's while away", await asAAgain.ExpectTitleAsync());
            Assert.Equal("a's live", await asAAgain.ExpectTitleAsync());
            await asAAgain.ExpectResumedAsync(null, 2);
        }
    }

    // covers: AC-6, AC-8
    [Fact]
    public async Task A_cursor_verifies_only_for_its_own_project_and_credential_and_changed_text_never()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        var (other, _) = await client.NotesProjectAsync(admin, AnyNotes, "Other");
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var secondSession = UserOf(await client.StartSessionAsync(key, project, user.UserId, Cancel));
        var someoneElse = await client.SignedInUserAsync(key, project, Cancel);
        var (keyBody, key1) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.DatabaseRead], "One");
        var (_, key2) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.DatabaseRead], "Two");
        var (_, agent1) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["realtime.read", "database.read"]);
        var (_, agent2) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["realtime.read", "database.read"], "Other agent");
        await host.StartRealtimeAsync();

        async Task<string> CursorOfAsync(string where, string? token)
        {
            var (socket, ready) = await host.SignedInAsync(where, token);
            await socket.DisposeAsync();
            return ready.Cursor();
        }

        async Task ResumeAsAsync(string where, string? token, string cursor, string? reason)
        {
            var (socket, _) = await host.SignedInAsync(where, token);
            await using (socket)
            {
                await socket.ResumeAsync(cursor, ("notes", "db.default.notes"));
                await socket.ExpectResumedAsync(reason);
            }
        }

        var guest = await CursorOfAsync(project, null);
        var mine = await CursorOfAsync(project, user.AccessToken);
        var ofKey1 = await CursorOfAsync(project, key1);
        var ofAgent1 = await CursorOfAsync(project, agent1);
        var otherGuest = await CursorOfAsync(other, null);

        // Its own credential, on a new connection.
        await ResumeAsAsync(project, null, guest, null);
        await ResumeAsAsync(project, user.AccessToken, mine, null);
        await ResumeAsAsync(project, key1, ofKey1, null);
        await ResumeAsAsync(project, agent1, ofAgent1, null);

        // Anything else.
        await ResumeAsAsync(project, secondSession.AccessToken, mine, "realtime.resume_invalid");
        await ResumeAsAsync(project, someoneElse.AccessToken, mine, "realtime.resume_invalid");
        await ResumeAsAsync(project, null, mine, "realtime.resume_invalid");
        await ResumeAsAsync(project, user.AccessToken, guest, "realtime.resume_invalid");
        await ResumeAsAsync(project, key2, ofKey1, "realtime.resume_invalid");
        await ResumeAsAsync(project, agent1, ofKey1, "realtime.resume_invalid");
        await ResumeAsAsync(project, agent2, ofAgent1, "realtime.resume_invalid");
        await ResumeAsAsync(project, null, otherGuest, "realtime.resume_invalid");
        await ResumeAsAsync(other, null, guest, "realtime.resume_invalid");

        // A rolled key's cursor does not carry to the new key.
        var rolled = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/api_keys/{keyBody.GetProperty("id").GetString()}/roll", admin, project,
            new { grace_period_seconds = 3600 }), Cancel), HttpStatusCode.Created, Cancel);
        await ResumeAsAsync(project, rolled.GetProperty("secret").GetString(), ofKey1, "realtime.resume_invalid");

        // One bit changed in the version, the nonce, the masked body or the tag; a truncated text; version 2.
        var raw = Base64Url.DecodeFromChars(guest.AsSpan(4));
        foreach (var at in (int[])[0, 5, 15, 35])
        {
            var changed = (byte[])raw.Clone();
            changed[at] ^= 0x10;
            await ResumeAsAsync(project, null, "rsm_" + Base64Url.EncodeToString(changed), "realtime.resume_invalid");
        }

        var version2 = (byte[])raw.Clone();
        version2[0] = 2;
        await ResumeAsAsync(project, null, "rsm_" + Base64Url.EncodeToString(version2), "realtime.resume_invalid");
        await ResumeAsAsync(project, null, guest[..^3], "realtime.resume_invalid");
        await ResumeAsAsync(project, null, "evt_01JZ0000000000000000000000", "realtime.resume_invalid");
    }

    // covers: AC-5, AC-7
    [Fact]
    public async Task A_label_change_a_rules_change_or_a_revoked_signing_key_in_the_gap_forces_a_fetch()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["label:pro"], create: ["users"]));
        var a = await client.SignedInUserAsync(key, project, Cancel);
        Assert.Equal(HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, a.UserId, new { labels = Pro }, Cancel)).StatusCode);
        await host.StartRealtimeAsync();

        async Task<string> DropAsync(string token)
        {
            var (socket, ready) = await host.SignedInAsync(project, token);
            await socket.DisposeAsync();
            return ready.Cursor();
        }

        async Task ExpectAsync(string token, string cursor, string? reason, int replayed = 0)
        {
            var (socket, _) = await host.SignedInAsync(project, token);
            await using (socket)
            {
                await socket.ResumeAsync(cursor, ("notes", "db.default.notes"));
                for (var i = 0; i < replayed; i++)
                {
                    await socket.ExpectAsync("event");
                }

                await socket.ExpectResumedAsync(reason, replayed);
            }
        }

        // The label held throughout: the gap's row is replayed.
        var cursor = await DropAsync(a.AccessToken);
        await client.InsertAsync(key, project, "notes", new { title = "for pro" });
        await host.DeliverAsync();
        await ExpectAsync(a.AccessToken, cursor, null, 1);

        // Any change to the user's own record in the gap, even one that keeps the label: fetch again.
        cursor = await DropAsync(a.AccessToken);
        await client.InsertAsync(key, project, "notes", new { title = "while the labels changed" });
        Assert.Equal(HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, a.UserId, new { labels = ProAndBeta }, Cancel)).StatusCode);
        await host.DeliverAsync();
        await ExpectAsync(a.AccessToken, cursor, "realtime.resume_changed");

        // Another user's change is not this caller's.
        var other = await client.SignedInUserAsync(key, project, Cancel);
        cursor = await DropAsync(a.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, other.UserId, new { labels = Pro }, Cancel)).StatusCode);
        await client.InsertAsync(key, project, "notes", new { title = "after another user's change" });
        await host.DeliverAsync();
        await ExpectAsync(a.AccessToken, cursor, null, 1);

        // Another session of the same user ending does not stop the replay.
        var spare = UserOf(await client.StartSessionAsync(key, project, a.UserId, Cancel));
        cursor = await DropAsync(a.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/auth/session", spare.AccessToken, project), Cancel)).StatusCode);
        await client.InsertAsync(key, project, "notes", new { title = "after the spare session ended" });
        await host.DeliverAsync();
        await ExpectAsync(a.AccessToken, cursor, null, 1);

        // A rules change in the gap.
        cursor = await DropAsync(a.AccessToken);
        await client.MigrateAsync(admin, project, SetRules("notes", read: ["label:pro"], create: ["users"], update: ["owner"]));
        await host.DeliverAsync();
        await ExpectAsync(a.AccessToken, cursor, "realtime.resume_changed");

        // A signing key revoked in the gap, then the same session refreshed onto the new key.
        cursor = await DropAsync(a.AccessToken);
        var keys = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/signing_keys", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var firstKey = keys.GetProperty("data")[0].GetProperty("id").GetString()!;
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/signing_keys", admin, project, new { }), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/signing_keys/{firstKey}", admin, project), Cancel)).StatusCode);
        await host.DeliverAsync();
        var refreshed = await JsonAsync(await client.SendAsync(Refresh(project, a.RefreshToken), Cancel), HttpStatusCode.OK, Cancel);
        await ExpectAsync(refreshed.GetProperty("access_token").GetString()!, cursor, "realtime.resume_changed");
    }

    // covers: AC-6, AC-7
    [Fact]
    public async Task An_ended_session_or_a_block_cannot_be_resumed_across()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        var a = await client.SignedInUserAsync(key, project, Cancel);
        await host.StartRealtimeAsync();

        var (socket, ready) = await host.SignedInAsync(project, a.AccessToken);
        await socket.DisposeAsync();
        var cursor = ready.Cursor();

        // The session ends; a new session of the same user cannot use the old cursor.
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/auth/session", a.AccessToken, project), Cancel)).StatusCode);
        await client.InsertAsync(key, project, "notes", new { title = "after sign out" });
        await host.DeliverAsync();
        var again = UserOf(await client.StartSessionAsync(key, project, a.UserId, Cancel));
        var (next, nextReady) = await host.SignedInAsync(project, again.AccessToken);
        await using (next)
        {
            await next.ResumeAsync(cursor, ("notes", "db.default.notes"));
            await next.ExpectResumedAsync("realtime.resume_invalid");
        }

        // Blocked and unblocked in the gap: the block ended the session, so a cursor of it cannot resume.
        Assert.Equal(HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, a.UserId, new { blocked = true }, Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.UpdateUserAsync(key, project, a.UserId, new { blocked = false }, Cancel)).StatusCode);
        await host.DeliverAsync();
        var afterBlock = UserOf(await client.StartSessionAsync(key, project, a.UserId, Cancel));
        var (blocked, _) = await host.SignedInAsync(project, afterBlock.AccessToken);
        await using (blocked)
        {
            await blocked.ResumeAsync(nextReady.Cursor(), ("notes", "db.default.notes"));
            await blocked.ExpectResumedAsync("realtime.resume_invalid");
        }
    }
}
