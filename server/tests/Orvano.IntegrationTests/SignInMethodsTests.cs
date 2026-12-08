using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The sign in switches and where each flow checks them (spec 0027, AC-12 to AC-14).</summary>
public sealed class SignInMethodsTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private const string Path = "/v1/auth/sign_in_methods";
    private const string FakeToken = "ore_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Task<long> CountAsync(string owner, string sql) => ScalarAsync<long>(owner, sql, Cancel);

    private static async Task SwitchAsync(HttpClient client, TestSession admin, string project, object body) =>
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, admin, project, body), Cancel), HttpStatusCode.OK, Cancel);

    // covers: AC-12, AC-16
    [Fact]
    public async Task The_switches_start_on_change_only_what_is_sent_and_write_one_event_per_real_change()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);

        var first = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, Path, viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        foreach (var name in new[] { "password", "magic_link", "passcode", "sign_up" })
        {
            Assert.True(first.GetProperty(name).GetBoolean());
        }

        Assert.Equal(JsonValueKind.Null, first.GetProperty("updated_at").ValueKind);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, viewer, project, new { magic_link = false }), Cancel),
            HttpStatusCode.Forbidden, "auth.role_required");

        // Bad bodies write nothing.
        var nulled = await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, admin, project, new { sign_up = (bool?)null }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("sign_up", Assert.Single(nulled.GetProperty("errors").EnumerateArray()).GetProperty("field").GetString());
        await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(InProject(HttpMethod.Patch, Path, admin, project, new { google = false })), Cancel),
            HttpStatusCode.BadRequest, "request.unknown_field");

        // A dry run answers the would be body and changes nothing.
        var dry = InProject(HttpMethod.Patch, Path, admin, project, new { passcode = false });
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var envelope = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(envelope.GetProperty("result").GetProperty("passcode").GetBoolean());
        Assert.Equal(0L, await CountAsync(owner, "SELECT count(*) FROM auth.sign_in_methods"));

        var changed = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, admin, project, new { magic_link = false, passcode = true }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.False(changed.GetProperty("magic_link").GetBoolean());
        Assert.True(changed.GetProperty("passcode").GetBoolean());
        Assert.Equal(JsonValueKind.String, changed.GetProperty("updated_at").ValueKind);
        var payload = JsonDocument.Parse((await ColumnAsync(owner, "SELECT payload::text FROM core.outbox_events WHERE type = 'sign_in_methods.updated'", Cancel)).Single()).RootElement;
        Assert.Equal(["magic_link"], payload.GetProperty("changed").EnumerateArray().Select(e => e.GetString()));
        Assert.True(payload.GetProperty("before").GetProperty("magic_link").GetBoolean());
        Assert.False(payload.GetProperty("after").GetProperty("magic_link").GetBoolean());
        Assert.Equal(1L, await CountAsync(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'sign_in_methods.updated' AND actor_type = 'account'"));

        // The same again changes nothing and writes nothing.
        await SwitchAsync(client, admin, project, new { magic_link = false });
        Assert.Equal(1L, await CountAsync(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'sign_in_methods.updated'"));
        var read = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, Path, viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(read.GetProperty("magic_link").GetBoolean());
    }

    // covers: AC-13
    [Fact]
    public async Task A_turned_off_method_refuses_before_any_limit_counts_and_ends_no_session()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Auth:Limits:Enabled"] = "true",
            ["Auth:Limits:Defaults:SignInPerIp:Max"] = "1",
            ["Auth:Limits:Defaults:EmailPerEmail:Max"] = "1",
        }, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, null, Cancel);
        var email = NewEmail();
        var user = UserOf(await client.SignUpAsync(project, email, Cancel));
        await SwitchAsync(client, admin, project, new { password = false, magic_link = false, passcode = false, sign_up = false });

        // Each refusal, three times over a budget of one: none is counted.
        for (var i = 0; i < 3; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email = NewEmail(), password = UserPassword }), Cancel),
                HttpStatusCode.Forbidden, "auth.method_disabled");
            await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = UserPassword }), Cancel),
                HttpStatusCode.Forbidden, "auth.method_disabled");
            await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/recovery", project, new { email, redirect_url = AppUrl }), Cancel),
                HttpStatusCode.Forbidden, "auth.method_disabled");
            await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/reset", project, new { token = FakeToken, password = UserPassword }), Cancel),
                HttpStatusCode.Forbidden, "auth.method_disabled");
            await ApiTestHost.ProblemAsync(await client.SendAsync(SendMagicLink(project, email), Cancel), HttpStatusCode.Forbidden, "auth.method_disabled");
            await ApiTestHost.ProblemAsync(await client.SendAsync(MagicLinkSignIn(project, FakeToken), Cancel), HttpStatusCode.Forbidden, "auth.method_disabled");
            await ApiTestHost.ProblemAsync(await client.SendAsync(SendPasscode(project, email), Cancel), HttpStatusCode.Forbidden, "auth.method_disabled");
            await ApiTestHost.ProblemAsync(await client.SendAsync(PasscodeSignIn(project, email, "123456"), Cancel), HttpStatusCode.Forbidden, "auth.method_disabled");
        }

        Assert.Equal(0L, await CountAsync(owner, "SELECT count(*) FROM auth.user_sign_in_failures"));

        // The session from before keeps working and refreshing; change password stays open.
        await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", user.AccessToken, project), Cancel), HttpStatusCode.OK, Cancel);
        var refreshed = await JsonAsync(await client.SendAsync(Refresh(project, user.RefreshToken), Cancel), HttpStatusCode.OK, Cancel);
        var change = new { current_password = UserPassword, new_password = "a fresh garden path 3" };
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.SendAsync(WithUser(HttpMethod.Post, "/v1/auth/password/change", refreshed.GetProperty("access_token").GetString(), project, change, "10.9.0.1"), Cancel)).StatusCode);

        // Back on, the first real attempt of each kind still fits the budget of one.
        await SwitchAsync(client, admin, project, new { password = true, magic_link = true });
        await client.SignInWithPasswordAsync(project, email, Cancel, "a fresh garden path 3");
        Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(SendMagicLink(project, email), Cancel)).StatusCode);
    }

    // covers: AC-14
    [Fact]
    public async Task Closed_sign_ups_stop_every_new_user_but_existing_users_still_sign_in()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var known = NewEmail();
        var stranger = NewEmail();
        var early = NewEmail();
        await client.SignUpAsync(project, known, Cancel);

        // A magic link asked for while sign ups were open, for an email with no user.
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(SendMagicLink(project, early), Cancel)).StatusCode);
        var link = TokenOf(await host.LinkToAsync(mailpit.Mailpit, early, Cancel));
        await SwitchAsync(client, admin, project, new { sign_up = false });

        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email = stranger, password = UserPassword }), Cancel),
            HttpStatusCode.Forbidden, "auth.sign_up_disabled");
        var tokensBefore = await CountAsync(owner, "SELECT count(*) FROM auth.sign_in_tokens");
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(SendMagicLink(project, stranger), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(SendPasscode(project, stranger), Cancel)).StatusCode);
        Assert.Equal(tokensBefore, await CountAsync(owner, "SELECT count(*) FROM auth.sign_in_tokens"));

        // The early link would create a user: refused, kept, and it works once sign ups open again.
        await ApiTestHost.ProblemAsync(await client.SendAsync(MagicLinkSignIn(project, link), Cancel), HttpStatusCode.Forbidden, "auth.sign_up_disabled");
        Assert.Equal(1L, await CountAsync(owner, "SELECT count(*) FROM auth.users"));

        // A known user still gets a code and signs in; a server key still creates users.
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(SendPasscode(project, known), Cancel)).StatusCode);
        var code = await host.CodeToAsync(mailpit.Mailpit, known, Cancel);
        await client.SignInWithPasscodeAsync(project, known, code, Cancel);
        await client.CreateUserIdAsync(key, project, Cancel, NewEmail());

        await SwitchAsync(client, admin, project, new { sign_up = true });
        await client.SignInWithMagicLinkAsync(project, link, Cancel);
        Assert.Equal(3L, await CountAsync(owner, "SELECT count(*) FROM auth.users"));
    }

    // covers: AC-20
    [Fact]
    public async Task Deleting_the_project_removes_its_row_and_keeps_the_others()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        foreach (var id in new[] { project, other })
        {
            await SwitchAsync(client, admin, id, new { sign_up = false });
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);
        for (var i = 0; i < 4; i++)
        {
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        Assert.Equal([other], await ColumnAsync(owner, "SELECT core.typeid('prj', project_id) FROM auth.sign_in_methods", Cancel));
    }
}
