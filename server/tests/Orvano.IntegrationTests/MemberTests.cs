using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Changing roles and the last admin guard (spec 0011, AC-9, AC-11).</summary>
public sealed class MemberAdminTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_admin_changes_a_role_with_its_event_and_audit_and_the_same_role_writes_nothing()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var grace = await host.SecondMemberAsync(admin, "developer", Cancel);

        var body = await JsonAsync(await client.SendAsync(Request(HttpMethod.Patch, $"/v1/members/{grace}", admin, new { role = "viewer" }), Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal("viewer", body.GetProperty("role").GetString());
        Assert.Equal("grace@orvano.example.com", body.GetProperty("email").GetString());
        Assert.Equal(["developer:viewer"], await ColumnAsync(owner, "SELECT (payload->>'from') || ':' || (payload->>'to') FROM core.outbox_events WHERE type = 'member.role_changed'", Cancel));
        Assert.Equal(["developer:viewer"], await ColumnAsync(owner, "SELECT (diff->'before'->>'role') || ':' || (diff->'after'->>'role') FROM core.audit_events WHERE action = 'member.role_changed'", Cancel));

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Patch, $"/v1/members/{grace}", admin, new { role = "viewer" }), Cancel)).StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'member.role_changed'", Cancel));

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Patch, "/v1/members/mem_01jf8k2m4q0000000000000000", admin, new { role = "viewer" }), Cancel), HttpStatusCode.NotFound, "member.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Delete, "/v1/members/mem_01jf8k2m4q0000000000000000", admin), Cancel), HttpStatusCode.NotFound, "member.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Patch, $"/v1/members/{grace}", admin, new { role = "owner" }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
    }

    [Fact]
    public async Task The_last_admin_can_be_neither_demoted_nor_removed()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var self = await MemberIdOfAsync(client, admin, admin.AccountId);

        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Patch, $"/v1/members/{self}", admin, new { role = "developer" }), Cancel), HttpStatusCode.Conflict, "member.last_admin");
        Assert.Contains("someone else an admin", problem.GetProperty("hint").GetString(), StringComparison.Ordinal);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Delete, $"/v1/members/{self}", admin), Cancel), HttpStatusCode.Conflict, "member.last_admin");
        Assert.Equal(["admin"], await ColumnAsync(owner, "SELECT role FROM projects.members", Cancel));
    }

    [Fact]
    public async Task An_admin_may_step_down_or_leave_while_another_admin_remains()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (_, grace) = await host.JoinAsync(admin, "admin", Cancel);
        var self = await MemberIdOfAsync(client, admin, admin.AccountId);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Patch, $"/v1/members/{self}", admin, new { role = "developer" }), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/invitations", admin), Cancel), HttpStatusCode.Forbidden, "auth.role_required");

        var graceSelf = await MemberIdOfAsync(client, grace, grace.AccountId);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Delete, $"/v1/members/{graceSelf}", grace), Cancel), HttpStatusCode.Conflict, "member.last_admin");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Patch, $"/v1/members/{self}", grace, new { role = "admin" }), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/members/{graceSelf}", grace), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/members", grace), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.members WHERE role = 'admin'", Cancel));
    }

    [Fact]
    public async Task Two_admins_demoting_each_other_at_once_leave_exactly_one_admin()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (graceMember, grace) = await host.JoinAsync(admin, "admin", Cancel);
        var adaMember = await MemberIdOfAsync(client, admin, admin.AccountId);

        for (var round = 0; round < 3; round++)
        {
            // Hold the organization row lock until both changes wait on it, so both have passed the role check and the
            // lock alone decides (otherwise the slower request may be refused by its role first, which proves less).
            await using var holder = new Npgsql.NpgsqlConnection(owner);
            await holder.OpenAsync(Cancel);
            await using var held = await holder.BeginTransactionAsync(Cancel);
            await using (var take = new Npgsql.NpgsqlCommand("SELECT id FROM projects.organizations FOR UPDATE", holder, held))
            {
                await take.ExecuteNonQueryAsync(Cancel);
            }

            using var one = host.Client();
            using var two = host.Client();
            var first = one.SendAsync(Request(HttpMethod.Patch, $"/v1/members/{graceMember}", admin, new { role = "viewer" }), Cancel);
            var second = two.SendAsync(Request(HttpMethod.Patch, $"/v1/members/{adaMember}", grace, new { role = "viewer" }), Cancel);
            await PipelineTestHost.WaitUntilAsync(
                async () => await ScalarAsync<long>(postgres.SuperuserFor(owner), "SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND query LIKE '%projects.organizations FOR UPDATE%'", Cancel) == 2,
                TimeSpan.FromSeconds(10), "both changes to wait on the organization lock");
            await held.CommitAsync(Cancel);
            var answers = await Task.WhenAll(first, second);

            Assert.Equal(1, answers.Count(a => a.StatusCode == HttpStatusCode.OK));
            Assert.Equal(1, answers.Count(a => a.StatusCode == HttpStatusCode.Conflict));
            Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.members WHERE role = 'admin'", Cancel));
            await ExecuteAsync(owner, "UPDATE projects.members SET role = 'admin'", Cancel);
        }
    }

    [Fact]
    public async Task Moving_an_admin_off_admin_revokes_every_invitation_they_made()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (graceMember, grace) = await host.JoinAsync(admin, "admin", Cancel);
        var link = await client.InviteAsync(grace, "linus@orvano.example.com", "admin", Cancel);
        await client.InviteAsync(admin, "ada2@orvano.example.com", "viewer", Cancel);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Patch, $"/v1/members/{graceMember}", admin, new { role = "developer" }), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("auth_members", Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Preview(link.Token), Cancel), HttpStatusCode.NotFound, "invitation.invalid");
        Assert.Equal(["ada2@orvano.example.com"], await ColumnAsync(owner, "SELECT email FROM auth.invitations", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'invitation.revoked' AND actor_type = 'system'", Cancel));
        Assert.Equal(["inviter_demoted"], await ColumnAsync(owner, "SELECT payload->>'reason' FROM core.outbox_events WHERE type = 'invitation.revoked'", Cancel));
    }

    internal static async Task<string> MemberIdOfAsync(HttpClient client, TestSession caller, string accountId)
    {
        var members = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/members?limit=200", caller), Cancel), HttpStatusCode.OK, Cancel);
        return members.GetProperty("data").EnumerateArray().Single(m => m.GetProperty("account_id").GetString() == accountId).GetProperty("id").GetString()!;
    }

    private async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var host = await PipelineTestHost.Create(owner, settings: Settings(), consumers: false).StartAsync(Cancel);
        return (host, owner, await host.ClaimAsAdminAsync(Cancel));
    }
}

/// <summary>Removing a member: access ends at once, the account follows, and nothing comes back (spec 0011, AC-10, AC-12).</summary>
public sealed class MemberRemovalTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_removed_member_loses_access_at_once_and_their_account_sessions_and_invitations_go_once()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (graceMember, grace) = await host.JoinAsync(admin, "admin", Cancel);
        await client.InviteAsync(grace, "linus@orvano.example.com", "viewer", Cancel);
        var graceAccount = AccountGuid(grace.AccountId);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/members/{graceMember}", admin), Cancel)).StatusCode);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/members", grace), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        var session = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", grace), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("none", session.GetProperty("access").GetString());
        Assert.Equal(["admin"], await ColumnAsync(owner, "SELECT diff->'before'->>'role' FROM core.audit_events WHERE action = 'member.removed'", Cancel));

        await host.RunRemovalPipelineAsync(Cancel);
        await ExecuteAsync(owner, "INSERT INTO core.jobs (id, kind, payload, state, run_at, attempts, created_at) SELECT gen_random_uuid(), kind, payload, 'queued', now(), 0, now() FROM core.jobs WHERE kind = 'auth.delete_account' LIMIT 1", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.accounts WHERE id = $1", Cancel, graceAccount));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions WHERE account_id = $1", Cancel, graceAccount));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.invitations", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'account.deleted'", Cancel));
        Assert.Equal(["inviter_removed"], await ColumnAsync(owner, "SELECT payload->>'reason' FROM core.events WHERE type = 'invitation.revoked'", Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", grace), Cancel), HttpStatusCode.Unauthorized, "auth.required");

        // The same email can be invited again: a fresh account.
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Request(HttpMethod.Post, "/v1/invitations", admin, new { email = "grace@orvano.example.com", role = "viewer" }), Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_member_row_added_for_a_deleted_account_is_removed_by_the_backstop()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (graceMember, grace) = await host.JoinAsync(admin, "developer", Cancel);
        var graceAccount = AccountGuid(grace.AccountId);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/members/{graceMember}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("auth_members", Cancel);

        // A late member job lands between the removal and the account deletion.
        await ExecuteAsync(owner, "INSERT INTO projects.members (id, organization_id, account_id, role, created_at, updated_at) SELECT gen_random_uuid(), id, $1, 'developer', now(), now() FROM projects.organizations", Cancel, graceAccount);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("projects_members", Cancel);

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.members WHERE account_id = $1", Cancel, graceAccount));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'member.removed'", Cancel));
    }

    [Fact]
    public async Task A_role_Orvano_does_not_know_gives_forbidden_and_an_error_line()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await ExecuteAsync(owner, "ALTER TABLE projects.members DROP CONSTRAINT ck_members_role", Cancel);
        await ExecuteAsync(owner, "UPDATE projects.members SET role = 'owner'", Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/members", admin), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Contains(host.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("does not know", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_claimant_can_be_removed_the_claim_stays_closed_and_a_restart_does_not_add_them_back()
    {
        var owner = await postgres.CreateDatabaseAsync();
        TestSession claimant;
        await using (var first = await HostAsync(owner))
        {
            claimant = await first.ClaimAsAdminAsync(Cancel);
            using var client = first.Client();
            var (_, grace) = await first.JoinAsync(claimant, "admin", Cancel);
            var claimantMember = await MemberAdminTests.MemberIdOfAsync(client, grace, claimant.AccountId);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/members/{claimantMember}", grace), Cancel)).StatusCode);
            await first.RunRemovalPipelineAsync(Cancel);

            Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.instance WHERE account_id IS NULL", Cancel));
            await ApiTestHost.ProblemAsync(await client.PostAsJsonAsync("/v1/setup/claim", ClaimBody(email: "mallory@orvano.example.com"), Cancel), HttpStatusCode.Conflict, "setup.already_claimed");
        }

        await using var second = await HostAsync(owner);
        await second.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.members WHERE account_id = $1", Cancel, AccountGuid(claimant.AccountId)));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.members", Cancel));
    }

    private static Guid AccountGuid(string id) => Orvano.Wire.Ids.AccountId.Parse(id, null).Value;

    private static async Task<OrvanoAppFactory> HostAsync(string owner) =>
        await PipelineTestHost.Create(owner, settings: Settings(), consumers: false).StartAsync(Cancel);

    private async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var host = await HostAsync(owner);
        return (host, owner, await host.ClaimAsAdminAsync(Cancel));
    }
}
