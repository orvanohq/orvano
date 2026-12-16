// Request bodies are written inline so each test reads as the call it makes.
#pragma warning disable CA1861

using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Ai.AgentTokens.Ending;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The critical scenarios of spec 0033 beyond the thread: rules, caps, refusals, ending and hygiene.</summary>
public sealed class AgentTokenScenarioTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string GracePassword = "another horse battery staple";
    private const string GraceEmail = "grace@orvano.example.com";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-3, AC-4, AC-6
    [Fact]
    public async Task Each_bad_field_is_refused_on_its_field_the_limit_counts_live_tokens_and_lists_follow_the_status()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Ai:AgentTokens:MaxLivePerProject"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);

        foreach (var (body, field) in new (object Body, string Field)[]
        {
            (new { name = " ", scopes = new[] { "database.read" } }, "name"),
            (new { name = "A\u0007B", scopes = new[] { "database.read" } }, "name"),
            (new { name = "A", scopes = Array.Empty<string>() }, "scopes"),
            (new { name = "A", scopes = new[] { "nope.read" } }, "scopes"),
            (new { name = "A", scopes = new[] { "auth.forward_client_ip" } }, "scopes"),
            (new { name = "A", scopes = new[] { "database.read" }, expires_in_seconds = 299 }, "expires_in_seconds"),
            (new { name = "A", scopes = new[] { "database.read" }, expires_in_seconds = 2_592_001 }, "expires_in_seconds"),
        })
        {
            var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/agent_tokens", admin, project, body), Cancel),
                HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Equal(field, problem.GetProperty("errors")[0].GetProperty("field").GetString());
        }

        var unknown = await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/agent_tokens", admin, project,
            new { name = "A", scopes = new[] { "nope.read", "database.read" } }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Contains("nope.read", unknown.GetRawText(), StringComparison.Ordinal);

        // The longest life is allowed; the limit counts live tokens only.
        var (first, _) = await client.IssueAgentTokenAsync(admin, project, Cancel, expiresInSeconds: 2_592_000);
        Assert.Equal(first.GetProperty("created_at").GetDateTimeOffset().AddDays(30), first.GetProperty("expires_at").GetDateTimeOffset());
        await client.IssueAgentTokenAsync(admin, project, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/agent_tokens", admin, project,
            new { name = "Third", scopes = new[] { "database.read" } }), Cancel), HttpStatusCode.Conflict, "agent_token.limit_reached");
        var firstId = first.GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/agent_tokens/{firstId}", admin, project), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/agent_tokens/{firstId}", admin, project), Cancel)).StatusCode);
        await client.IssueAgentTokenAsync(admin, project, Cancel, name: "Third");

        var live = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/agent_tokens", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["Third", "Claude Code"], live.GetProperty("data").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        var all = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/agent_tokens?status=all", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var revoked = all.GetProperty("data").EnumerateArray().Single(t => t.GetProperty("id").GetString() == firstId);
        Assert.Equal(("revoked", "person"), (revoked.GetProperty("status").GetString(), revoked.GetProperty("revoked_reason").GetString()));

        // Another project's header never finds the token, and a viewer may read but not change.
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/agent_tokens/{firstId}", admin, other), Cancel), HttpStatusCode.NotFound, "agent_token.not_found");
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/agent_tokens", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/agent_tokens", viewer, other, new { name = "A", scopes = new[] { "database.read" } }), Cancel),
            HttpStatusCode.Forbidden, "auth.role_required");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/agent_tokens/{firstId}", viewer, project), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
    }

    // covers: AC-2
    [Fact]
    public async Task No_token_or_hash_reaches_a_log_another_body_an_event_an_audit_row_or_an_idempotency_record()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Logging:LogLevel:Default"] = "Debug" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var create = InProject(HttpMethod.Post, "/v1/agent_tokens", admin, project, new { name = "Claude Code", scopes = new[] { "database.read" } });
        create.Headers.Add("Idempotency-Key", "agent-create-1");
        var body = await JsonAsync(await client.SendAsync(create, Cancel), HttpStatusCode.Created, Cancel);
        var token = body.GetProperty("token").GetString()!;
        var id = body.GetProperty("id").GetString()!;

        var retry = InProject(HttpMethod.Post, "/v1/agent_tokens", admin, project, new { name = "Claude Code", scopes = new[] { "database.read" } });
        retry.Headers.Add("Idempotency-Key", "agent-create-1");
        await ApiTestHost.ProblemAsync(await client.SendAsync(retry, Cancel), HttpStatusCode.Conflict, "idempotency.response_unavailable");

        var dry = InProject(HttpMethod.Post, "/v1/agent_tokens", admin, project, new { name = "Dry", scopes = new[] { "database.read" } });
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var envelope = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(envelope.GetProperty("dry_run").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, envelope.GetProperty("result").GetProperty("token").ValueKind);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM ai.agent_tokens", Cancel));

        var bodies = new StringBuilder();
        foreach (var request in new[]
        {
            AsAgent(HttpMethod.Get, "/v1/agent_token", token),
            AsAgent(HttpMethod.Get, "/v1/test/rows/notes", token, project),
            AsAgent(HttpMethod.Get, "/v1/agent_token", token[..^1] + (token[^1] == 'a' ? 'b' : 'a')),
            AsAgent(HttpMethod.Get, "/v1/agent_token", "ora_short"),
            AsAgent(HttpMethod.Get, "/v1/agent_tokens", token),
            InProject(HttpMethod.Get, $"/v1/agent_tokens/{id}", admin, project),
            InProject(HttpMethod.Delete, $"/v1/agent_tokens/{id}", admin, project),
            AsAgent(HttpMethod.Get, "/v1/agent_token", token),
        })
        {
            bodies.Append(await (await client.SendAsync(request, Cancel)).Content.ReadAsStringAsync(Cancel));
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        var hashBase64 = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        string[] secrets = [token, hash, hashBase64];
        var logs = string.Join('\n', host.Logs.Entries.Select(e => $"{e.Message} {e.Exception}"));
        var stored = string.Join('\n', await ColumnAsync(owner, """
            SELECT payload::text FROM core.outbox_events
            UNION ALL SELECT payload::text FROM core.events
            UNION ALL SELECT coalesce(diff::text, '') || coalesce(actor_name, '') FROM core.audit_events
            UNION ALL SELECT coalesce(response_body::text, '') FROM core.idempotency_keys
            """, Cancel));
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, logs, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, bodies.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(secret, stored, StringComparison.Ordinal);
        }
    }

    // covers: AC-11, AC-12, AC-18
    [Fact]
    public async Task The_issuer_caps_the_agent_and_ending_the_issuer_ends_their_tokens_once()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["any"]));
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        var (graceMember, grace) = await host.JoinAsync(admin, "developer", Cancel, GraceEmail);
        var (writer, token) = await client.IssueAgentTokenAsync(grace, project, Cancel, scopes: ["database.read", "database.write"]);
        var (_, second) = await client.IssueAgentTokenAsync(grace, project, Cancel, scopes: ["database.read"], name: "Second");
        await host.Consumers().RunConsumerOnceAsync("ai_issuers", Cancel);

        // Binding: another project by route or header.
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, $"/v1/projects/{other}", token), Cancel), HttpStatusCode.NotFound, "project.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/db/default/schema", token, other), Cancel), HttpStatusCode.Forbidden, "project.mismatch");

        // A developer's agent writes; the same agent after the demotion only reads.
        await client.CreatedRowAsync(token, project, "by agent");
        await JsonAsync(await client.SendAsync(Request(HttpMethod.Patch, $"/v1/members/{graceMember}", admin, new { role = "viewer" }), Cancel), HttpStatusCode.OK, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(CreateRow(token, project, "no"), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        var capped = await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/default/migrations", token, json: new { operations = new[] { CreateTable("tags") } }), Cancel),
            HttpStatusCode.Forbidden, "auth.role_required");
        Assert.Contains("issued this agent token is a viewer", capped.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(["by agent"], await client.TitlesAsync(token, project));
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/db/default/schema", token), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(AsAgent(HttpMethod.Delete, "/v1/agent_token", second), Cancel)).StatusCode);

        // Removing the issuer stops the token at once, and the ending job revokes it once.
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/members/{graceMember}", admin), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", token), Cancel), HttpStatusCode.Unauthorized, "agent_token.issuer_inactive");
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("ai_issuers", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        var raw = AgentTokenId.Parse(writer.GetProperty("id").GetString()!, null).Value;
        Assert.Equal(["issuer_removed"], await ColumnAsync(owner, "SELECT revoked_reason FROM ai.agent_tokens WHERE id = $1", Cancel, raw));
        Assert.Equal(["system issuer_removed"], await ColumnAsync(owner,
            "SELECT actor_type || ' ' || (diff->'after'->>'reason') FROM core.audit_events WHERE action = 'agent_token.revoked' AND target_id = $1", Cancel, writer.GetProperty("id").GetString()!));

        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        await host.EnqueueJobAsync(AiJobs.RevokeIssuerTokens, new RevokeIssuerTokens(AccountId.Parse(grace.AccountId, null), "issuer_removed", DateTimeOffset.UtcNow), Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
    }

    // covers: AC-18 (a token made after the event survives)
    [Fact]
    public async Task Signing_out_everywhere_revokes_the_tokens_made_before_it_and_spares_a_later_one()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, grace) = await host.JoinAsync(admin, "developer", Cancel, GraceEmail);
        var (before, _) = await client.IssueAgentTokenAsync(grace, project, Cancel, name: "Before");
        await host.Consumers().RunConsumerOnceAsync("ai_issuers", Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, "/v1/account/sessions", grace), Cancel)).StatusCode);
        var again = await host.SignInAsync(Cancel, GraceEmail, GracePassword);
        var (after, afterToken) = await client.IssueAgentTokenAsync(again, project, Cancel, name: "After");
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("ai_issuers", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(["issuer_signed_out"], await ColumnAsync(owner, "SELECT revoked_reason FROM ai.agent_tokens WHERE id = $1", Cancel,
            AgentTokenId.Parse(before.GetProperty("id").GetString()!, null).Value));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM ai.agent_tokens WHERE id = $1 AND revoked_at IS NOT NULL", Cancel,
            AgentTokenId.Parse(after.GetProperty("id").GetString()!, null).Value));
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", afterToken), Cancel), HttpStatusCode.OK, Cancel);
    }

    // covers: AC-13, AC-14
    [Fact]
    public async Task Rules_bind_an_agent_without_admin_and_a_dry_run_only_token_changes_nothing_but_itself()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["users"], create: ["any"]));
        await client.CreatedRowAsync(key, project, "closed");

        var (_, plain) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read"]);
        var (_, full) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "admin"]);
        Assert.Empty(await client.TitlesAsync(plain, project));
        Assert.Equal(["closed"], await client.TitlesAsync(full, project));

        var (_, dry) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"], dryRunOnly: true);
        var refused = await ApiTestHost.ProblemAsync(await client.SendAsync(CreateRow(dry, project, "no"), Cancel), HttpStatusCode.Forbidden, "agent_token.dry_run_only");
        Assert.Equal("Resend the request with the header Orvano-Dry-Run: true, or ask the person who issued this token for one that may make changes.", refused.GetProperty("hint").GetString());
        foreach (var value in new[] { "false", "yes" })
        {
            var request = CreateRow(dry, project, "no");
            request.Headers.Add("Orvano-Dry-Run", value);
            await ApiTestHost.ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.Forbidden, "agent_token.dry_run_only");
        }

        var preview = CreateRow(dry, project, "preview");
        preview.Headers.Add("Orvano-Dry-Run", "TRUE");
        Assert.True((await JsonAsync(await client.SendAsync(preview, Cancel), HttpStatusCode.OK, Cancel)).GetProperty("dry_run").GetBoolean());
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/db/default/schema", dry), Cancel), HttpStatusCode.OK, Cancel);
        var planned = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/default/migrations", dry, json: new { operations = new[] { CreateTable("tags") } }, dryRun: true), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.True(planned.GetProperty("dry_run").GetBoolean());
        Assert.Equal(["closed"], await client.TitlesAsync(key, project));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM db_meta.migrations WHERE status = 'planned'", Cancel));
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(AsAgent(HttpMethod.Delete, "/v1/agent_token", dry), Cancel)).StatusCode);
    }

    // covers: AC-10, AC-13
    [Fact]
    public async Task An_agent_reads_and_writes_rows_through_the_management_twins_under_its_scopes_and_the_rules()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["users"], create: ["any"]));
        await client.CreatedRowAsync(key, project, "closed");

        var (_, reader) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read"]);
        var (_, full) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write", "admin"]);
        Assert.Empty(await TwinTitlesAsync(client, reader));
        Assert.Equal(["closed"], await TwinTitlesAsync(client, full));

        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/default/tables/notes/rows", reader, json: new { title = "no" }), Cancel),
            HttpStatusCode.Forbidden, "auth.scope_required");
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/default/tables/notes/rows", full, json: new { title = "made" }), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Equal(["closed", "made"], await TwinTitlesAsync(client, full));
    }

    // covers: AC-15 (and spec 0061, AC-1)
    [Fact]
    public async Task An_agent_plans_but_never_applies_a_drop_and_needs_admin_to_apply_rules()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        var (_, writer) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);
        var (_, adminAgent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.write", "admin"], name: "Admin agent");

        // Additive: applied by the agent.
        var add = await PlanAsAgentAsync(client, writer, AddColumn("notes", "body", "text"));
        var applied = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/default/migrations/{add}/apply", writer, json: new { }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.StartsWith("agt_", applied.GetProperty("applied_by").GetProperty("id").GetString(), StringComparison.Ordinal);

        // Destructive: planned by the agent, waits for a person instead of running, applied by a person.
        var drop = await PlanAsAgentAsync(client, writer, Op("drop_column", "notes", new { column = "body" }));
        var waits = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/default/migrations/{drop}/apply", writer, json: new { confirm = new[] { "notes.body" } }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal("planned", waits.GetProperty("status").GetString());
        Assert.Equal("pending", waits.GetProperty("pending_approval").GetProperty("status").GetString());
        Assert.Equal("planned", (await ColumnAsync(owner, "SELECT status FROM db_meta.migrations WHERE core.typeid('mig', id) = $1", Cancel, drop)).Single());
        await JsonAsync(await client.ApplyAsync(admin, project, drop, ["notes.body"]), HttpStatusCode.OK, Cancel);

        // Rules: waits without admin, applied with it.
        var rules = await PlanAsAgentAsync(client, writer, SetRules("notes", read: ["guests"]));
        var rulesWait = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/default/migrations/{rules}/apply", writer, json: new { }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.StartsWith("apr_", rulesWait.GetProperty("pending_approval").GetProperty("id").GetString(), StringComparison.Ordinal);
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/db/default/migrations/{rules}/apply", adminAgent, json: new { }), Cancel), HttpStatusCode.OK, Cancel);
    }

    // covers: AC-19, AC-21
    [Fact]
    public async Task Deleting_the_project_forgets_its_tokens_and_the_trim_removes_tokens_ended_over_30_days_with_no_event()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartAsync(postgres, Cancel, null, services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        await using var _h = host;
        using var client = host.Client();
        var gone = await client.CreateProjectIdAsync(admin, "Gone", Cancel);
        var kept = await client.CreateProjectIdAsync(admin, "Kept", Cancel);
        var (_, goneToken) = await client.IssueAgentTokenAsync(admin, gone, Cancel);
        var (revoked, _) = await client.IssueAgentTokenAsync(admin, kept, Cancel, name: "Revoked");
        await client.IssueAgentTokenAsync(admin, kept, Cancel, name: "Expires", expiresInSeconds: 300);
        var (_, live) = await client.IssueAgentTokenAsync(admin, kept, Cancel, name: "Live", expiresInSeconds: 2_592_000);
        await host.Consumers().RunConsumerOnceAsync("ai_projects", Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{gone}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("ai_projects", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM ai.agent_tokens WHERE core.typeid('prj', project_id) = $1", Cancel, gone));
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", goneToken), Cancel), HttpStatusCode.Unauthorized, "agent_token.invalid");

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/agent_tokens/{revoked.GetProperty("id").GetString()}", admin, kept), Cancel)).StatusCode);
        clock.Advance(TimeSpan.FromDays(29));
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        await host.EnqueueJobAsync(AiJobs.TrimAgentTokens, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(3L, await ScalarAsync<long>(owner, "SELECT count(*) FROM ai.agent_tokens", Cancel));

        clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromHours(1));
        await host.EnqueueJobAsync(AiJobs.TrimAgentTokens, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(["Live"], await ColumnAsync(owner, "SELECT name FROM ai.agent_tokens", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/agent_token", live), Cancel), HttpStatusCode.Unauthorized, "agent_token.expired");
    }

    // covers: AC-10
    [Fact]
    public async Task Every_agent_mark_of_the_real_host_follows_the_rules_and_exactly_the_listed_operations_carry_one()
    {
        await using var host = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase);
        var sources = host.Services.GetRequiredService<IEnumerable<EndpointDataSource>>();
        Assert.Empty(AgentCoverage.Check(sources));

        var marked = sources.SelectMany(s => s.Endpoints)
            .Where(e => e.Metadata.GetMetadata<AllowsAgentsMetadata>() is not null)
            .Select(e => e.Metadata.GetMetadata<IEndpointNameMetadata>()!.EndpointName)
            .Order(StringComparer.Ordinal);
        Assert.Equal(["approval.get", "approval.list", "bucket.create", "bucket.get", "bucket.list", "bucket.request_delete", "bucket.update", "bucket_file.delete", "bucket_file.download", "bucket_file.get", "bucket_file.list", "bucket_file.replace", "bucket_file.sign_url", "bucket_file.update", "bucket_file.upload", "bucket_upload.append", "bucket_upload.cancel", "bucket_upload.create", "bucket_upload.get", "bucket_upload.head",
            "db_backup.create", "db_backup.get", "db_backup.list", "doc.get", "doc.list", "doc.search", "email_template.test", "function.create", "function.deploy", "function.get", "function.list", "function.request_delete", "function.update", "function_build.cancel", "function_build.create", "function_build.get", "function_build.list", "function_build.logs",
            "function_deployment.activate", "function_deployment.create", "function_deployment.get", "function_deployment.list", "function_github_link.deploy", "function_github_link.get", "function_github_link.set", "function_run.get", "function_run.list", "function_runtime.list", "function_trigger.create", "function_trigger.delete", "function_trigger.get", "function_trigger.list", "function_trigger.update",
            "log.explain", "log.list", "migration.apply", "migration.discard", "migration.get", "migration.list", "migration.plan", "project.get", "project.get_overview", "project_database.create", "project_database.get", "project_database.list", "project_database.request_delete", "project_usage.get", "realtime_stats.get", "room_rule.create", "room_rule.delete", "room_rule.get", "room_rule.list", "room_rule.update",
            "schema.get", "schema.stats", "schema.types", "secret.list", "secret.set", "sign_in_methods.get", "sign_in_methods.update", "site.create", "site.deploy", "site.get", "site.list", "site.request_delete", "site.rollback",
            "site_deployment.create", "site_deployment.get", "site_deployment.list", "site_deployment.logs", "site_deployment.promote", "skill.get", "skill.list", "table.get", "table.plan_rules",
            "table_row.count", "table_row.create", "table_row.create_many", "table_row.delete", "table_row.get", "table_row.list", "table_row.update",
            "webhook.create", "webhook.delete", "webhook.get", "webhook.list", "webhook.recover", "webhook.send_test", "webhook.update", "webhook_event_type.list",
            "webhook_message.get", "webhook_message.list", "webhook_message.replay"], marked);
    }

    [Fact]
    public async Task A_mark_off_management_without_a_role_on_a_session_endpoint_outside_a_project_or_with_a_read_scope_on_a_change_is_reported()
    {
        await using var bad = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase, configureServices: s => s.AddV1Endpoints(v1 =>
        {
            var group = v1.MapGroup("/planted");
            group.MapGet("/server", () => "x").WithSurface(ApiSurface.Server).RequiresNoScope().AllowsAgents();
            group.MapGet("/norole", () => "x").WithSurface(ApiSurface.Management).RequiresProject().AllowsAgents();
            group.MapGet("/session", () => "x").WithSurface(ApiSurface.Management).RequiresSession().RequiresProject().AllowsAgents();
            group.MapGet("/noproject", () => "x").WithSurface(ApiSurface.Management).RequiresRole(ApiRole.Viewer).AllowsAgents();
            group.MapPost("/readchange", () => "x").WithSurface(ApiSurface.Management).RequiresRole(ApiRole.Developer).RequiresProject().AllowsAgents(ApiScopes.DatabaseRead);
            group.MapPost("/fine", () => "x").WithSurface(ApiSurface.Management).RequiresRole(ApiRole.Developer).RequiresProject().AllowsAgents(ApiScopes.DatabaseWrite);
        }));

        var violations = AgentCoverage.Check(bad.Services.GetRequiredService<IEnumerable<EndpointDataSource>>());

        Assert.Contains(violations, v => v.StartsWith("GET /v1/planted/server allows agents but is not a management endpoint", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("GET /v1/planted/norole allows agents but carries no role mark", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("GET /v1/planted/session allows agents and is marked .RequiresSession()", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("GET /v1/planted/noproject allows agents but acts in no project", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("POST /v1/planted/readchange makes a change and allows agents with the read scope database.read", StringComparison.Ordinal));
        Assert.DoesNotContain(violations, v => v.Contains("/v1/planted/fine", StringComparison.Ordinal));
    }

    private static async Task<List<string>> TwinTitlesAsync(HttpClient client, string token) =>
        [.. (await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/db/default/tables/notes/rows", token), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("data").EnumerateArray().Select(r => r.GetProperty("title").GetString()!).Order(StringComparer.Ordinal)];

    private static async Task<string> PlanAsAgentAsync(HttpClient client, string token, params object[] operations) =>
        (await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/default/migrations", token, json: new { operations }), Cancel), HttpStatusCode.Created, Cancel))
            .GetProperty("id").GetString()!;
}
