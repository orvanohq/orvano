// Request bodies are written inline so each test reads as the call it makes.
#pragma warning disable CA1861

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The critical scenarios of spec 0061 beyond the thread: locks, exactly once, every void reason a test can reach, failures, dry runs and isolation.</summary>
public sealed class ApprovalScenarioTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-8
    [Fact]
    public async Task A_decision_on_a_held_row_is_told_to_wait_and_two_approves_at_once_apply_the_plan_once()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, agent) = await ProjectWithAgentAsync(client, admin);
        var drop = await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "body" }));
        var approval = await WaitAsync(client, agent, drop, ["notes.body"]);

        await using (var held = new NpgsqlConnection(owner))
        {
            await held.OpenAsync(Cancel);
            await using var transaction = await held.BeginTransactionAsync(Cancel);
            await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM ai.approvals FOR UPDATE", held, transaction))
            {
                await lockRow.ExecuteScalarAsync(Cancel);
            }

            foreach (var decision in new[] { "approve", "reject" })
            {
                using var response = await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approval}/{decision}", admin, project, new { }), Cancel);
                await ApiTestHost.ProblemAsync(response, HttpStatusCode.Conflict, "approval.in_progress");
                Assert.Equal("5", response.Headers.GetValues("Retry-After").Single());
            }
        }

        var answers = await Task.WhenAll(
            client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approval}/approve", admin, project, new { }), Cancel),
            client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approval}/approve", admin, project, new { }), Cancel));
        Assert.Single(answers, a => a.StatusCode == HttpStatusCode.OK);
        var other = Assert.Single(answers, a => a.StatusCode == HttpStatusCode.Conflict);
        var code = (await JsonAsync(other, HttpStatusCode.Conflict, Cancel)).GetProperty("code").GetString();
        Assert.Contains(code, new[] { "approval.in_progress", "approval.decided" });
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'migration.applied' AND payload->>'migration_id' = $1", Cancel, drop));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'approval.approved'", Cancel));
    }

    // covers: AC-8, AC-9
    [Fact]
    public async Task A_plan_applied_by_a_person_changed_under_the_approval_or_expired_never_runs_again()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, agent) = await ProjectWithAgentAsync(client, admin, "extra", "third");

        // Applied directly by a person: the approve learns plan_applied.
        var drop = await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "body" }));
        var applied = await WaitAsync(client, agent, drop, ["notes.body"]);
        await JsonAsync(await client.ApplyAsync(admin, project, drop, ["notes.body"]), HttpStatusCode.OK, Cancel);
        var stale = await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{applied}/approve", admin, project, new { }), Cancel),
            HttpStatusCode.Conflict, "approval.stale");
        Assert.Contains("plan_applied", stale.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'migration.applied' AND payload->>'migration_id' = $1", Cancel, drop));

        // The stored plan changed under the approval: its digest no longer matches.
        var extra = await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "extra" }));
        var changed = await WaitAsync(client, agent, extra, ["notes.extra"]);
        await ExecuteAsync(owner, "UPDATE db_meta.migrations SET description = description, statements = statements || ARRAY['SELECT 1'] WHERE core.typeid('mig', id) = $1", Cancel, extra);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{changed}/approve", admin, project, new { }), Cancel),
            HttpStatusCode.Conflict, "approval.stale");
        Assert.Equal("plan_changed", await VoidReasonAsync(owner, changed));
        Assert.Equal(["extra"], await ColumnsAsync(owner, "extra"));

        // Past its expiry: approve and reject change nothing, and it reads expired.
        var third = await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "third" }));
        var expired = await WaitAsync(client, agent, third, ["notes.third"]);
        clock.Advance(TimeSpan.FromHours(25));
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{expired}/approve", admin, project, new { }), Cancel),
            HttpStatusCode.Conflict, "approval.expired");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{expired}/reject", admin, project, new { }), Cancel),
            HttpStatusCode.Conflict, "approval.expired");
        var read = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/approvals/{expired}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("expired", read.GetProperty("status").GetString());
        Assert.Equal("pending", await ScalarAsync<string>(owner, "SELECT status FROM ai.approvals WHERE core.typeid('apr', id) = $1", Cancel, expired));
        Assert.Equal(0, (await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/approvals/count", admin, project), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("pending").GetInt32());
    }

    // covers: AC-10
    [Fact]
    public async Task An_issuer_demoted_to_viewer_voids_the_approval_of_their_agent()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        await client.MigrateAsync(admin, project, AddColumn("notes", "body", "text"));
        var (graceMember, grace) = await host.JoinAsync(admin, "developer", Cancel);
        var (_, agent) = await client.IssueAgentTokenAsync(grace, project, Cancel, scopes: ["database.read", "database.write"]);
        var drop = await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "body" }));
        var approval = await WaitAsync(client, agent, drop, ["notes.body"]);

        await JsonAsync(await client.SendAsync(Request(HttpMethod.Patch, $"/v1/members/{graceMember}", admin, new { role = "viewer" }), Cancel), HttpStatusCode.OK, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approval}/approve", admin, project, new { }), Cancel),
            HttpStatusCode.Conflict, "approval.stale");
        Assert.Equal("issuer_role", await VoidReasonAsync(owner, approval));
        Assert.Equal(["body"], await ColumnsAsync(owner, "body"));
    }

    // covers: spec 0101 AC-7
    [Theory]
    [InlineData("revoke", "agent_revoked")]
    [InlineData("demote", "issuer_role")]
    [InlineData("remove", "issuer_inactive")]
    public async Task What_ends_an_agents_cap_waits_for_a_running_plan_and_voids_the_next_one(string how, string voided)
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Database:Tenant:LockTimeout"] = "00:00:20" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        await client.MigrateAsync(admin, project, AddColumn("notes", "body", "text"), AddColumn("notes", "extra", "text"));
        var (graceMember, grace) = await host.JoinAsync(admin, "developer", Cancel);
        var (token, agent) = await client.IssueAgentTokenAsync(grace, project, Cancel, scopes: ["database.read", "database.write"]);
        var first = await WaitAsync(client, agent, await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "body" })), ["notes.body"]);
        var second = await WaitAsync(client, agent, await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "extra" })), ["notes.extra"]);

        HttpRequestMessage Ending() => how switch
        {
            "revoke" => InProject(HttpMethod.Delete, $"/v1/agent_tokens/{token.GetProperty("id").GetString()}", admin, project),
            "demote" => Request(HttpMethod.Patch, $"/v1/members/{graceMember}", admin, new { role = "viewer" }),
            _ => Request(HttpMethod.Delete, $"/v1/members/{graceMember}", admin),
        };

        Task<HttpResponseMessage> approve;
        await using (var held = new NpgsqlConnection(owner))
        {
            // The plan runs into a held schema, so it stays halfway: after its cap was checked, before it applied.
            await held.OpenAsync(Cancel);
            await using var transaction = await held.BeginTransactionAsync(Cancel);
            await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM db_meta.schemas FOR UPDATE", held, transaction))
            {
                await lockRow.ExecuteScalarAsync(Cancel);
            }

            approve = client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{first}/approve", admin, project, new { }), Cancel);
            await WaitForLockAsync(owner, "db_meta.schemas");

            // A change that meets it waits its limit, answers 503 and changes nothing.
            using var refused = await client.SendAsync(Ending(), Cancel);
            await ApiTestHost.ProblemAsync(refused, HttpStatusCode.ServiceUnavailable, "service.unavailable");
            Assert.True(refused.Headers.Contains("Retry-After"));
        }

        await JsonAsync(await approve, HttpStatusCode.OK, Cancel);
        Assert.Empty(await ColumnsAsync(owner, "body"));

        // One that finished first voids the plan.
        using (var ended = await client.SendAsync(Ending(), Cancel))
        {
            Assert.True(ended.IsSuccessStatusCode, $"{ended.StatusCode}");
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{second}/approve", admin, project, new { }), Cancel),
            HttpStatusCode.Conflict, "approval.stale");
        Assert.Equal(voided, await VoidReasonAsync(owner, second));
        Assert.Equal(["extra"], await ColumnsAsync(owner, "extra"));
    }

    // covers: AC-11
    [Fact]
    public async Task A_busy_schema_leaves_the_approval_pending_with_no_audit_row_and_a_later_approve_runs_it()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Database:Tenant:LockTimeout"] = "00:00:01" });
        await using var _h = host;
        using var client = host.Client();
        var (project, agent) = await ProjectWithAgentAsync(client, admin);
        var drop = await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "body" }));
        var approval = await WaitAsync(client, agent, drop, ["notes.body"]);

        await using (var held = new NpgsqlConnection(owner))
        {
            await held.OpenAsync(Cancel);
            await using var transaction = await held.BeginTransactionAsync(Cancel);
            await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM db_meta.schemas FOR UPDATE", held, transaction))
            {
                await lockRow.ExecuteScalarAsync(Cancel);
            }

            using var busy = await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approval}/approve", admin, project, new { }), Cancel);
            await ApiTestHost.ProblemAsync(busy, HttpStatusCode.Conflict, "db.apply_in_progress");
            Assert.True(busy.Headers.Contains("Retry-After"));
        }

        Assert.Equal("pending", await ScalarAsync<string>(owner, "SELECT status FROM ai.approvals", Cancel));
        Assert.Equal(["approval.requested"], await ColumnAsync(owner, "SELECT action FROM core.audit_events WHERE action LIKE 'approval.%'", Cancel));
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approval}/approve", admin, project, new { }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Empty(await ColumnsAsync(owner, "body"));
    }

    // covers: AC-8, AC-13
    [Fact]
    public async Task A_dry_run_decision_changes_nothing_and_a_retried_key_replays_the_first_answer()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, agent) = await ProjectWithAgentAsync(client, admin);
        var drop = await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "body" }));
        var approval = await WaitAsync(client, agent, drop, ["notes.body"]);
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        foreach (var decision in new[] { "approve", "reject" })
        {
            var request = InProject(HttpMethod.Post, $"/v1/approvals/{approval}/{decision}", admin, project, new { });
            request.Headers.Add("Orvano-Dry-Run", "true");
            var envelope = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);
            Assert.True(envelope.GetProperty("dry_run").GetBoolean());
            Assert.Equal(decision == "approve" ? "approved" : "rejected", envelope.GetProperty("result").GetProperty("status").GetString());
        }

        Assert.Equal("pending", await ScalarAsync<string>(owner, "SELECT status FROM ai.approvals", Cancel));
        Assert.Equal(["body"], await ColumnsAsync(owner, "body"));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));

        HttpRequestMessage Keyed()
        {
            var request = InProject(HttpMethod.Post, $"/v1/approvals/{approval}/approve", admin, project, new { note = "Once." });
            request.Headers.Add("Idempotency-Key", "approve-1");
            return request;
        }

        var first = await JsonAsync(await client.SendAsync(Keyed(), Cancel), HttpStatusCode.OK, Cancel);
        using var again = await client.SendAsync(Keyed(), Cancel);
        Assert.Equal(first.GetProperty("decided_at").GetString(), (await JsonAsync(again, HttpStatusCode.OK, Cancel)).GetProperty("decided_at").GetString());
        Assert.True(again.Headers.Contains("Idempotency-Replayed"));
    }

    // covers: AC-2, AC-4, AC-6
    [Fact]
    public async Task Each_token_asks_for_its_own_approval_and_sees_only_its_own_and_another_project_sees_none()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, first) = await ProjectWithAgentAsync(client, admin);
        var (_, second) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read"], name: "Reader");
        var (_, writer) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"], name: "Second writer");
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);

        var drop = await PlanAsAgentAsync(client, first, Op("drop_column", "notes", new { column = "body" }));
        var mine = await WaitAsync(client, first, drop, ["notes.body"]);
        var theirs = await WaitAsync(client, writer, drop, ["notes.body"]);
        Assert.NotEqual(mine, theirs);

        // A read only token still reads its own (none), never another's.
        var none = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/approvals?status=all", second), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Empty(none.GetProperty("data").EnumerateArray());
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/approvals/{mine}", writer), Cancel), HttpStatusCode.NotFound, "approval.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/approvals/count", first), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");

        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/approvals/{mine}", admin, other), Cancel), HttpStatusCode.NotFound, "approval.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{mine}/approve", admin, other, new { }), Cancel),
            HttpStatusCode.NotFound, "approval.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/approvals?status=later", admin, project), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");

        var page = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/approvals?limit=1", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(theirs, Assert.Single(page.GetProperty("data").EnumerateArray()).GetProperty("id").GetString());
        var next = page.GetProperty("next_cursor").GetString();
        var rest = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/approvals?limit=1&cursor={next}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(mine, Assert.Single(rest.GetProperty("data").EnumerateArray()).GetProperty("id").GetString());
    }

    // covers: AC-1, AC-3
    [Fact]
    public async Task A_rules_change_from_an_agent_without_admin_waits_and_runs_when_a_person_approves()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, agent) = await ProjectWithAgentAsync(client, admin);

        var rules = await PlanAsAgentAsync(client, agent, SetRules("notes", read: ["users"]));
        var waits = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/default/migrations/{rules}/apply", agent, json: new { confirm = Array.Empty<string>() }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal("planned", waits.GetProperty("status").GetString());
        var approval = waits.GetProperty("pending_approval").GetProperty("id").GetString()!;

        var seen = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/approvals/{approval}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("Change permission rules of notes", seen.GetProperty("title").GetString());
        var preview = seen.GetProperty("preview");
        Assert.True(preview.GetProperty("changes_rules").GetBoolean());
        Assert.False(preview.GetProperty("destructive").GetBoolean());
        Assert.Equal(["notes"], preview.GetProperty("affects").EnumerateArray().Select(a => a.GetString()));
        var table = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/default/tables/notes", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["any"], table.GetProperty("rules").GetProperty("read").EnumerateArray().Select(a => a.GetString()));

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approval}/approve", admin, project, new { }), Cancel), HttpStatusCode.OK, Cancel);
        table = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/default/tables/notes", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["users"], table.GetProperty("rules").GetProperty("read").EnumerateArray().Select(a => a.GetString()));
    }

    // covers: AC-22 (the approval metrics)
    [Fact]
    public async Task Requests_decisions_and_voids_are_counted_and_dry_runs_are_not()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        // Only this host's meters: each host has its own meter factory, so other tests running at the same time do not count here.
        var factory = host.Services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>();
        var measured = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, factory)
                && (instrument.Name.StartsWith("orvano.ai.approvals.", StringComparison.Ordinal) || instrument.Name == "orvano.db.agent_applies_queued"))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            measured.Enqueue(instrument.Name + " " + value + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.Start();

        var (project, agent) = await ProjectWithAgentAsync(client, admin, "extra");

        // A dry run apply asks for no approval and counts nothing.
        var extra = await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "extra" }));
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/default/migrations/{extra}/apply", agent, json: new { confirm = new[] { "notes.extra" } }, dryRun: true), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Empty(measured);

        var drop = await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "body" }));
        var approved = await WaitAsync(client, agent, drop, ["notes.body"]);
        Assert.Equal(["orvano.ai.approvals.requested 1 kind=migration", "orvano.db.agent_applies_queued 1 reason=destructive"], measured.ToArray());

        // Asking again for the same plan returns the same approval and counts nothing more.
        Assert.Equal(approved, await WaitAsync(client, agent, drop, ["notes.body"]));
        Assert.Equal(2, measured.Count);

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approved}/approve", admin, project, new { }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("orvano.ai.approvals.decided 1 kind=migration decision=approved", measured.Last());

        // The approve moved the schema on, so the agent plans again on the new version.
        extra = await PlanAsAgentAsync(client, agent, Op("drop_column", "notes", new { column = "extra" }));
        var rejected = await WaitAsync(client, agent, extra, ["notes.extra"]);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{rejected}/reject", admin, project, new { note = "No." }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal("orvano.ai.approvals.decided 1 kind=migration decision=rejected", measured.Last());

        // A new approval after the reject counts again; a dry run decision on it counts nothing.
        var voided = await WaitAsync(client, agent, extra, ["notes.extra"]);
        var before = measured.Count;
        using (var dryApprove = InProject(HttpMethod.Post, $"/v1/approvals/{voided}/approve", admin, project, new { }))
        {
            dryApprove.Headers.Add("Orvano-Dry-Run", "true");
            await JsonAsync(await client.SendAsync(dryApprove, Cancel), HttpStatusCode.OK, Cancel);
        }

        Assert.Equal(before, measured.Count);

        // A person applies the plan directly: the approve finds it applied and voids the approval.
        await JsonAsync(await client.ApplyAsync(admin, project, extra, ["notes.extra"]), HttpStatusCode.OK, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{voided}/approve", admin, project, new { }), Cancel),
            HttpStatusCode.Conflict, "approval.stale");
        Assert.Equal(
        [
            "orvano.ai.approvals.requested 1 kind=migration", "orvano.db.agent_applies_queued 1 reason=destructive", "orvano.ai.approvals.decided 1 kind=migration decision=approved",
            "orvano.ai.approvals.requested 1 kind=migration", "orvano.db.agent_applies_queued 1 reason=destructive", "orvano.ai.approvals.decided 1 kind=migration decision=rejected",
            "orvano.ai.approvals.requested 1 kind=migration", "orvano.db.agent_applies_queued 1 reason=destructive",
            "orvano.ai.approvals.decided 1 kind=migration decision=voided", "orvano.ai.approvals.voided 1 kind=migration reason=plan_applied",
        ], measured.ToArray());
    }

    private static async Task<(string Project, string Agent)> ProjectWithAgentAsync(HttpClient client, TestSession admin, params string[] moreColumns)
    {
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        await client.MigrateAsync(admin, project, [AddColumn("notes", "body", "text"), .. moreColumns.Select(c => AddColumn("notes", c, "text"))]);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);
        return (project, agent);
    }

    /// <summary>Waits until a statement that names <paramref name="table"/> is waiting for a lock.</summary>
    private async Task WaitForLockAsync(string owner, string table)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await ScalarAsync<long>(postgres.SuperuserFor(owner), "SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND datname = current_database() AND query LIKE '%' || $1 || '%'", Cancel, table) > 0)
            {
                return;
            }

            await Task.Delay(50, Cancel);
        }

        Assert.Fail($"Nothing waited for {table}.");
    }

    private static async Task<string> WaitAsync(HttpClient client, string agent, string migration, string[] confirm) =>
        (await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/default/migrations/{migration}/apply", agent, json: new { confirm }), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("pending_approval").GetProperty("id").GetString()!;

    private static async Task<string> PlanAsAgentAsync(HttpClient client, string token, params object[] operations) =>
        (await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/default/migrations", token, json: new { operations }), Cancel), HttpStatusCode.Created, Cancel))
            .GetProperty("id").GetString()!;

    private static Task<string?> VoidReasonAsync(string owner, string approval) =>
        ScalarAsync<string>(owner, "SELECT void_reason FROM ai.approvals WHERE core.typeid('apr', id) = $1", Cancel, approval);

    private static Task<List<string>> ColumnsAsync(string owner, string column) =>
        ColumnAsync(owner, "SELECT a.attname::text FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid WHERE c.relname = 'notes' AND a.attname = $1 AND NOT a.attisdropped",
            Cancel, column);
}
