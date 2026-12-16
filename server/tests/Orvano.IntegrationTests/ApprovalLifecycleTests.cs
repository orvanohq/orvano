// Request bodies are written inline so each test reads as the call it makes.
#pragma warning disable CA1861

using System.Net;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Ai.Approvals.Lifecycle;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0061, AC-15 and AC-16: the recheck after a plan or a token changes, the heal step, the trim and a project delete.</summary>
public sealed class ApprovalLifecycleTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Consumer = "ai_approvals";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-15
    [Fact]
    public async Task A_discarded_plan_and_a_revoked_token_void_their_approvals_as_the_system()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        await client.MigrateAsync(admin, project, AddColumn("notes", "body", "text"), AddColumn("notes", "extra", "text"));
        var (_, first) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"], name: "First");
        var (second, secondToken) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"], name: "Second");
        await host.Consumers().RunConsumerOnceAsync(Consumer, Cancel);

        var drop = await PlanAsAgentAsync(client, first, Op("drop_column", "notes", new { column = "body" }));
        var discarded = await WaitAsync(client, first, drop, ["notes.body"]);
        var other = await PlanAsAgentAsync(client, secondToken, Op("drop_column", "notes", new { column = "extra" }));
        var revoked = await WaitAsync(client, secondToken, other, ["notes.extra"]);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/db/default/migrations/{drop}", admin, project), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/agent_tokens/{second.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);
        await RecheckAsync(host);

        Assert.Equal(["voided:plan_missing:", "voided:agent_revoked:"], await ColumnAsync(owner,
            "SELECT status || ':' || coalesce(void_reason, '') || ':' || coalesce(decided_by::text, '') FROM ai.approvals ORDER BY created_at", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'approval.voided' AND actor_type = 'system'", Cancel));
        _ = (discarded, revoked);

        // Running it again changes nothing.
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        await host.EnqueueJobAsync(ApprovalJobs.Recheck, new RecheckApprovals(Orvano.Wire.Ids.ProjectId.Parse(project, null), null, null, null), Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
    }

    // covers: AC-15
    [Fact]
    public async Task An_applied_migration_whose_approval_still_reads_pending_is_healed_to_approved_by_its_person()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        await client.MigrateAsync(admin, project, AddColumn("notes", "body", "text"));
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);
        await host.Consumers().RunConsumerOnceAsync(Consumer, Cancel);

        var drop = await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "body" }));
        var approval = await WaitAsync(client, agent, drop, ["notes.body"]);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approval}/approve", admin, project, new { }), Cancel), HttpStatusCode.OK, Cancel);

        const string Lost = "UPDATE ai.approvals SET status = 'pending', decided_by = NULL, decided_at = NULL";
        const string Decision = "SELECT status || ':' || core.typeid('acc', decided_by) FROM ai.approvals";
        Assert.Equal(approval, await ScalarAsync<string>(owner, "SELECT core.typeid('apr', approval_id) FROM db_meta.migrations WHERE status = 'applied' AND approval_id IS NOT NULL", Cancel));

        // As if the approve's own commit was lost after the migration committed: a recheck for any other event, run
        // before the one for its own migration.applied, heals it from the migration row and never voids it.
        await ExecuteAsync(owner, Lost, Cancel);
        await host.EnqueueJobAsync(ApprovalJobs.Recheck, new RecheckApprovals(Orvano.Wire.Ids.ProjectId.Parse(project, null), null, null, null), Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal($"approved:{admin.AccountId}", await ScalarAsync<string>(owner, Decision, Cancel));

        // The event's own job heals it the same way.
        await ExecuteAsync(owner, Lost, Cancel);
        await RecheckAsync(host);
        Assert.Equal($"approved:{admin.AccountId}", await ScalarAsync<string>(owner, Decision, Cancel));

        // A person approving it again sees it approved and nothing runs twice.
        await ExecuteAsync(owner, Lost, Cancel);
        var again = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approval}/approve", admin, project, new { }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("approved", again.GetProperty("status").GetString());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM db_meta.migrations WHERE status = 'applied' AND approval_id IS NOT NULL", Cancel));
        await host.Relay().RelayOnceAsync(Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.events WHERE type = 'migration.applied' AND payload->>'approval_id' IS NOT NULL", Cancel));
    }

    // covers: AC-16
    [Fact]
    public async Task The_trim_removes_approvals_ended_over_90_days_with_no_event_and_a_deleted_project_takes_its_approvals()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();

        // A pending approval goes with its project.
        var (gone, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]), "Gone");
        await client.MigrateAsync(admin, gone, AddColumn("notes", "body", "text"));
        var (_, goneAgent) = await client.IssueAgentTokenAsync(admin, gone, Cancel, scopes: ["database.read", "database.write"]);
        await WaitAsync(client, goneAgent, await PlanAsAgentAsync(client, goneAgent, Op("drop_column", "notes", new { column = "body" })), ["notes.body"]);
        await host.Consumers().RunConsumerOnceAsync("ai_projects", Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{gone}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("ai_projects", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM ai.approvals", Cancel));

        // A decided approval stays 90 days.
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]), "Kept");
        await client.MigrateAsync(admin, project, AddColumn("notes", "body", "text"));
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);
        var rejected = await WaitAsync(client, agent, await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "body" })), ["notes.body"]);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{rejected}/reject", admin, project, new { }), Cancel), HttpStatusCode.OK, Cancel);

        clock.Advance(TimeSpan.FromDays(89));
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        await host.EnqueueJobAsync(ApprovalJobs.Trim, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM ai.approvals", Cancel));

        clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromHours(1));
        await host.EnqueueJobAsync(ApprovalJobs.Trim, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM ai.approvals", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
    }

    private static async Task RecheckAsync(OrvanoAppFactory host)
    {
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync(Consumer, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
    }

    private static async Task<string> WaitAsync(HttpClient client, string agent, string migration, string[] confirm) =>
        (await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/default/migrations/{migration}/apply", agent, json: new { confirm }), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("pending_approval").GetProperty("id").GetString()!;

    private static async Task<string> PlanAsAgentAsync(HttpClient client, string token, params object[] operations) =>
        (await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/default/migrations", token, json: new { operations }), Cancel), HttpStatusCode.Created, Cancel))
            .GetProperty("id").GetString()!;
}
