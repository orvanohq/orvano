using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Previewing and accepting an invite link, and the member it becomes (spec 0011, AC-6, AC-7, AC-13).</summary>
public sealed class InvitationAcceptTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string GraceEmail = "Grace@Orvano.Example.com";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_preview_shows_the_email_role_organization_inviter_and_expiry()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var invitation = await client.InviteAsync(admin, GraceEmail, "developer", Cancel);

        var preview = await JsonAsync(await client.SendAsync(Preview(invitation.Token), Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal(GraceEmail, preview.GetProperty("email").GetString());
        Assert.Equal("developer", preview.GetProperty("role").GetString());
        Assert.Equal(Organization, preview.GetProperty("organization").GetProperty("name").GetString());
        Assert.Equal(Name, preview.GetProperty("invited_by_name").GetString());
        Assert.Equal(invitation.Body.GetProperty("expires_at").GetString(), preview.GetProperty("expires_at").GetString());
    }

    [Fact]
    public async Task Invalid_expired_and_used_links_are_refused_and_create_nothing()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();

        await ApiTestHost.ProblemAsync(await client.SendAsync(Preview("not-a-token"), Cancel), HttpStatusCode.NotFound, "invitation.invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Preview(new string('A', 43)), Cancel), HttpStatusCode.NotFound, "invitation.invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Accept(new string('A', 43)), Cancel), HttpStatusCode.NotFound, "invitation.invalid");

        var expiring = await client.InviteAsync(admin, "late@orvano.example.com", "viewer", Cancel);
        await ExecuteAsync(owner, "UPDATE auth.invitations SET expires_at = now() - interval '1 minute'", Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Preview(expiring.Token), Cancel), HttpStatusCode.Gone, "invitation.expired");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Accept(expiring.Token), Cancel), HttpStatusCode.Gone, "invitation.expired");

        var used = await client.InviteAsync(admin, GraceEmail, "viewer", Cancel);
        await client.AcceptAsync(used.Token, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Accept(used.Token), Cancel), HttpStatusCode.NotFound, "invitation.invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Preview(used.Token), Cancel), HttpStatusCode.NotFound, "invitation.invalid");

        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.accounts", Cancel));
    }

    [Fact]
    public async Task Accepting_makes_the_account_and_session_then_the_member_with_the_invited_role()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var invitation = await client.InviteAsync(admin, GraceEmail, "developer", Cancel);

        using var response = await client.SendAsync(Accept(invitation.Token, name: "  Grace Hopper "), Cancel);
        var session = await SessionFromAsync(response, HttpStatusCode.Created, Cancel);

        Assert.Equal("/v1/account/session", response.Headers.Location!.OriginalString);
        Assert.Equal("pending", session.Body.GetProperty("access").GetString());
        Assert.Equal(JsonValueKind.Null, session.Body.GetProperty("organization").ValueKind);
        Assert.Equal(GraceEmail, session.Body.GetProperty("account").GetProperty("email").GetString());
        Assert.Equal("Grace Hopper", session.Body.GetProperty("account").GetProperty("name").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.invitations", Cancel));
        Assert.Equal(["developer"], await ColumnAsync(owner, "SELECT pending_role FROM auth.accounts WHERE email_normalized = 'grace@orvano.example.com'", Cancel));
        Assert.Equal(["account.signed_in", "invitation.accepted"],
            (await ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE actor_id = $1 ORDER BY type", Cancel, Guid.Parse(OrvanoIdText(session.AccountId)))).Distinct());
        var pending = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("pending", pending.GetProperty("access").GetString());
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/members", session), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");

        await host.RunMemberPipelineAsync(Cancel);

        var member = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("member", member.GetProperty("access").GetString());
        Assert.Equal("developer", member.GetProperty("role").GetString());
        Assert.Equal(Organization, member.GetProperty("organization").GetProperty("name").GetString());
        Assert.Equal([""], await ColumnAsync(owner, "SELECT coalesce(pending_role, '') FROM auth.accounts WHERE email_normalized = 'grace@orvano.example.com'", Cancel));
        Assert.Equal(["system"], await ColumnAsync(owner, "SELECT actor_type FROM core.audit_events WHERE action = 'member.added' AND diff->'after'->>'role' = 'developer'", Cancel));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/members", session), Cancel)).StatusCode);
    }

    [Fact]
    public async Task The_event_twice_and_the_job_twice_make_one_member_and_a_retry_after_removal_adds_nothing()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var invitation = await client.InviteAsync(admin, GraceEmail, "viewer", Cancel);
        var session = await client.AcceptAsync(invitation.Token, Cancel);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("projects_members", Cancel);

        // The event delivered again: rewind the bookmark, so the consumer queues the job a second time.
        await ExecuteAsync(owner, "UPDATE core.event_cursors SET position = 0 WHERE consumer = 'projects_members'", Cancel);
        await host.Consumers().RunConsumerOnceAsync("projects_members", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await ExecuteAsync(owner, "INSERT INTO core.jobs (id, kind, payload, state, run_at, attempts, created_at) SELECT gen_random_uuid(), kind, payload, 'queued', now(), 0, now() FROM core.jobs WHERE kind = 'projects.add_member' LIMIT 1", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.members WHERE account_id = $1", Cancel, Guid.Parse(OrvanoIdText(session.AccountId))));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'member.added'", Cancel));

        // A job retried after the member was removed (the account deleted): nothing is added back.
        await ExecuteAsync(owner, "DELETE FROM projects.members WHERE account_id = $1", Cancel, Guid.Parse(OrvanoIdText(session.AccountId)));
        await ExecuteAsync(owner, "DELETE FROM auth.accounts WHERE id = $1", Cancel, Guid.Parse(OrvanoIdText(session.AccountId)));
        await ExecuteAsync(owner, "INSERT INTO core.jobs (id, kind, payload, state, run_at, attempts, created_at) SELECT gen_random_uuid(), kind, payload, 'queued', now(), 0, now() FROM core.jobs WHERE kind = 'projects.add_member' LIMIT 1", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.members WHERE account_id = $1", Cancel, Guid.Parse(OrvanoIdText(session.AccountId))));
    }

    [Fact]
    public async Task A_member_job_made_dead_is_redone_by_the_next_start()
    {
        var owner = await postgres.CreateDatabaseAsync();
        TestSession session;
        await using (var first = await HostAsync(owner))
        {
            var admin = await first.ClaimAsAdminAsync(Cancel);
            using var client = first.Client();
            var invitation = await client.InviteAsync(admin, GraceEmail, "admin", Cancel);
            session = await client.AcceptAsync(invitation.Token, Cancel);
            await first.Relay().RelayOnceAsync(Cancel);
            await first.Consumers().RunConsumerOnceAsync("projects_members", Cancel);
        }

        await ExecuteAsync(owner, "UPDATE core.jobs SET state = 'dead', dead_at = now() WHERE kind = 'projects.add_member'", Cancel);

        await using var second = await HostAsync(owner);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'projects.add_member' AND state = 'queued'", Cancel));
        await second.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(["admin"], await ColumnAsync(owner, "SELECT role FROM projects.members WHERE account_id = $1", Cancel, Guid.Parse(OrvanoIdText(session.AccountId))));
    }

    [Fact]
    public async Task Two_accepts_of_one_link_at_once_give_exactly_one_account()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var invitation = await client.InviteAsync(admin, GraceEmail, "viewer", Cancel);

        var answers = await Task.WhenAll(Enumerable.Range(0, 3).Select(async _ =>
        {
            using var each = host.Client();
            using var response = await each.SendAsync(Accept(invitation.Token), Cancel);
            return response.StatusCode;
        }));

        Assert.Equal(1, answers.Count(a => a == HttpStatusCode.Created));
        Assert.All(answers.Where(a => a != HttpStatusCode.Created), a => Assert.Equal(HttpStatusCode.NotFound, a));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.accounts WHERE email_normalized = 'grace@orvano.example.com'", Cancel));
    }

    [Fact]
    public async Task Accepting_ends_another_accounts_session_in_the_same_browser()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var invitation = await client.InviteAsync(admin, GraceEmail, "viewer", Cancel);

        using var response = await client.SendAsync(Accept(invitation.Token, cookieOf: admin), Cancel);
        await SessionFromAsync(response, HttpStatusCode.Created, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", admin), Cancel), HttpStatusCode.Unauthorized, "auth.required");
        Assert.Equal(["1"], await ColumnAsync(owner, "SELECT payload->>'sessions_ended' FROM core.outbox_events WHERE type = 'account.signed_in' ORDER BY seq DESC LIMIT 1", Cancel));
    }

    [Fact]
    public async Task Https_origin_name_and_password_rules_apply()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var invitation = await client.InviteAsync(admin, GraceEmail, "viewer", Cancel);

        using (var foreign = Accept(invitation.Token))
        {
            foreign.Headers.Add("Origin", "https://evil.example.com");
            await ApiTestHost.ProblemAsync(await client.SendAsync(foreign, Cancel), HttpStatusCode.Forbidden, "auth.csrf_failed");
        }

        using (var plain = Accept(invitation.Token))
        {
            plain.Headers.Host = "orvano.example.com";
            await ApiTestHost.ProblemAsync(await client.SendAsync(plain, Cancel), HttpStatusCode.BadRequest, "auth.https_required");
        }

        var shortPassword = await ApiTestHost.ProblemAsync(await client.SendAsync(Accept(invitation.Token, password: "short"), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("password", shortPassword.GetProperty("errors")[0].GetProperty("field").GetString());
        var noName = await ApiTestHost.ProblemAsync(await client.SendAsync(Accept(invitation.Token, name: "  "), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("name", noName.GetProperty("errors")[0].GetProperty("field").GetString());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.invitations", Cancel));
    }

    [Fact]
    public async Task A_dry_run_accept_makes_nothing_and_sets_no_cookie()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var invitation = await client.InviteAsync(admin, GraceEmail, "viewer", Cancel);

        using var request = Accept(invitation.Token);
        request.Headers.Add("Orvano-Dry-Run", "true");
        using var response = await client.SendAsync(request, Cancel);
        var answer = await JsonAsync(response, HttpStatusCode.OK, Cancel);
        Assert.Equal(201, answer.GetProperty("status").GetInt32());
        var body = answer.GetProperty("result");
        Assert.Equal("pending", body.GetProperty("access").GetString());

        Assert.Null(SetCookie(response));
        Assert.Equal(JsonValueKind.Null, body.GetProperty("csrf_token").ValueKind);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.accounts", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.invitations", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'invitation.accepted'", Cancel));
    }

    private static string OrvanoIdText(string id) => Orvano.Wire.Ids.AccountId.Parse(id, null).Value.ToString();

    private static async Task<OrvanoAppFactory> HostAsync(string owner) =>
        await PipelineTestHost.Create(owner, settings: Settings(), consumers: false).StartAsync(Cancel);

    private async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var host = await HostAsync(owner);
        return (host, owner, await host.ClaimAsAdminAsync(Cancel));
    }
}
