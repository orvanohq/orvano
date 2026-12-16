// Request bodies are written inline so each test reads as the call it makes.
#pragma warning disable CA1861

using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The approval queue of spec 0061: an agent's apply waits, a person decides, and the plan runs once or never.</summary>
public sealed class ApprovalQueueTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-1, AC-3, AC-4, AC-7, AC-21
    [Fact]
    public async Task An_agents_drop_waits_a_developer_approves_it_and_it_runs_once_as_that_person()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        await client.MigrateAsync(admin, project, AddColumn("notes", "body", "text"));
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel, "ada@orvano.example.com");

        var drop = await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "body" }));
        var waits = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/default/migrations/{drop}/apply", agent,
            json: new { confirm = new[] { "notes.body" }, reason = "  The body column is unused.  " }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("planned", waits.GetProperty("status").GetString());
        var approvalId = waits.GetProperty("pending_approval").GetProperty("id").GetString()!;
        Assert.StartsWith("apr_", approvalId, StringComparison.Ordinal);
        Assert.Equal(["body"], await ColumnsAsync(owner, "body"));

        // The agent sees its own approval, with no person's name.
        var mine = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/approvals", agent), Cancel), HttpStatusCode.OK, Cancel);
        var listed = Assert.Single(mine.GetProperty("data").EnumerateArray());
        Assert.Equal(approvalId, listed.GetProperty("id").GetString());
        Assert.Equal("The body column is unused.", listed.GetProperty("reason").GetString());
        Assert.Equal("migration", listed.GetProperty("kind").GetString());
        Assert.Equal(drop, listed.GetProperty("target_id").GetString());
        Assert.True(listed.GetProperty("preview").GetProperty("destructive").GetBoolean());
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("issued_by").GetProperty("name").ValueKind);
        Assert.Equal("api", listed.GetProperty("via").GetString());

        // A viewer reads and counts, but may not decide; an agent may not decide at all.
        var count = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/approvals/count", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(1, count.GetProperty("pending").GetInt32());
        var seen = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/approvals/{approvalId}", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(string.IsNullOrEmpty(seen.GetProperty("issued_by").GetProperty("name").GetString()));
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approvalId}/approve", viewer, project, new { }), Cancel),
            HttpStatusCode.Forbidden, "auth.role_required");
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/approvals/{approvalId}/approve", agent, json: new { }), Cancel),
            HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Equal(["body"], await ColumnsAsync(owner, "body"));

        // The developer approves: the plan runs as them, once.
        var approved = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approvalId}/approve", developer, project, new { note = "Fine." }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal("approved", approved.GetProperty("status").GetString());
        Assert.Equal("Fine.", approved.GetProperty("note").GetString());
        Assert.Equal(developer.AccountId, approved.GetProperty("decided_by").GetProperty("id").GetString());
        Assert.Empty(await ColumnsAsync(owner, "body"));
        var migration = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/db/default/migrations/{drop}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("applied", migration.GetProperty("status").GetString());
        Assert.Equal(developer.AccountId, migration.GetProperty("applied_by").GetProperty("id").GetString());

        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approvalId}/approve", developer, project, new { }), Cancel),
            HttpStatusCode.Conflict, "approval.decided");
        count = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/approvals/count", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0, count.GetProperty("pending").GetInt32());

        // Two events, each with its audit row: requested by the agent, approved by the developer.
        Assert.Equal(["approval.requested:agent", "approval.approved:account"], await ColumnAsync(owner,
            "SELECT action || ':' || actor_type FROM core.audit_events WHERE action LIKE 'approval.%' ORDER BY occurred_at, id", Cancel));
        var applied = await ScalarAsync<string>(owner,
            "SELECT payload->>'approval_id' FROM core.outbox_events WHERE type = 'migration.applied' ORDER BY seq DESC LIMIT 1", Cancel);
        Assert.Equal(approvalId, applied);
    }

    // covers: AC-5, AC-9, AC-10, AC-12
    [Fact]
    public async Task A_plan_that_went_stale_is_voided_on_approve_and_never_runs()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        await client.MigrateAsync(admin, project, AddColumn("notes", "body", "text"));
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);

        var drop = await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "body" }));
        var approvalId = await WaitAsync(client, agent, drop, ["notes.body"]);
        await client.MigrateAsync(admin, project, AddColumn("notes", "extra", "text"));

        var stale = await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approvalId}/approve", admin, project, new { }), Cancel),
            HttpStatusCode.Conflict, "approval.stale");
        Assert.Contains("plan_stale", stale.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(["body"], await ColumnsAsync(owner, "body"));
        var voided = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/approvals/{approvalId}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("voided", voided.GetProperty("status").GetString());
        Assert.Equal("plan_stale", voided.GetProperty("void_reason").GetString());
        Assert.Equal(admin.AccountId, voided.GetProperty("decided_by").GetProperty("id").GetString());

        var decided = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/approvals?status=decided", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(approvalId, Assert.Single(decided.GetProperty("data").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(["approval.requested", "approval.voided"], await ColumnAsync(owner,
            "SELECT action FROM core.audit_events WHERE action LIKE 'approval.%' ORDER BY occurred_at, id", Cancel));
    }

    // covers: AC-2, AC-6, AC-11, AC-13
    [Fact]
    public async Task A_reject_keeps_the_plan_a_repeat_apply_reuses_the_approval_and_a_revoked_agent_voids_it()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Ai:Approvals:MaxPendingPerProject"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        await client.MigrateAsync(admin, project, AddColumn("notes", "body", "text"), AddColumn("notes", "extra", "text"));
        var (token, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);

        var drop = await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "body" }));

        // The reason is checked first, for any caller; a wrong confirm is refused as it is to a person.
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/default/migrations/{drop}/apply", agent,
            json: new { confirm = new[] { "notes.body" }, reason = new string('r', 501) }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/default/migrations/{drop}/apply", agent, json: new { }), Cancel),
            HttpStatusCode.UnprocessableEntity, "db.confirmation_required");

        // A dry run says what would happen and stores nothing.
        var dry = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/default/migrations/{drop}/apply", agent, json: new { confirm = new[] { "notes.body" } }, dryRun: true), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.True(dry.GetProperty("dry_run").GetBoolean());
        Assert.Equal("pending", dry.GetProperty("result").GetProperty("pending_approval").GetProperty("status").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM ai.approvals", Cancel));

        var first = await WaitAsync(client, agent, drop, ["notes.body"]);
        Assert.Equal(first, await WaitAsync(client, agent, drop, ["notes.body"]));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM ai.approvals", Cancel));

        // The project's one pending slot is taken.
        var other = await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "extra" }));
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/default/migrations/{other}/apply", agent, json: new { confirm = new[] { "notes.extra" } }), Cancel),
            HttpStatusCode.Conflict, "approval.limit_reached");

        var rejected = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{first}/reject", admin, project, new { note = "Keep it." }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal("rejected", rejected.GetProperty("status").GetString());
        var plan = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/db/default/migrations/{drop}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("planned", plan.GetProperty("status").GetString());
        var seen = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/approvals/{first}", agent), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("Keep it.", seen.GetProperty("note").GetString());

        // A new apply after the reject makes a new approval; the agent's token then goes, and the approve voids it.
        var second = await WaitAsync(client, agent, drop, ["notes.body"]);
        Assert.NotEqual(first, second);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(
            InProject(HttpMethod.Delete, $"/v1/agent_tokens/{token.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{second}/approve", admin, project, new { }), Cancel),
            HttpStatusCode.Conflict, "approval.stale");
        Assert.Equal("agent_revoked", await ScalarAsync<string>(owner, "SELECT void_reason FROM ai.approvals WHERE core.typeid('apr', id) = $1", Cancel, second));
        Assert.Equal(["body"], await ColumnsAsync(owner, "body"));
    }

    private static async Task<string> WaitAsync(HttpClient client, string agent, string migration, string[] confirm) =>
        (await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/default/migrations/{migration}/apply", agent, json: new { confirm }), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("pending_approval").GetProperty("id").GetString()!;

    private static async Task<string> PlanAsAgentAsync(HttpClient client, string token, params object[] operations) =>
        (await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/default/migrations", token, json: new { operations }), Cancel), HttpStatusCode.Created, Cancel))
            .GetProperty("id").GetString()!;

    private static Task<List<string>> ColumnsAsync(string owner, string column) =>
        ColumnAsync(owner, "SELECT a.attname::text FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid WHERE c.relname = 'notes' AND a.attname = $1 AND NOT a.attisdropped",
            Cancel, column);
}
