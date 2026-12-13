// Request bodies and tool arguments are written inline so each test reads as the call it makes.
#pragma warning disable CA1861

using System.Net;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0067, AC-10 to AC-14: an agent asks to delete a bucket or a function, and only a person's approval deletes it.</summary>
public sealed class McpDeleteApprovalTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Consumer = "ai_approvals";

    private const string Decision = "SELECT status || ':' || coalesce(void_reason, '') || ':' || coalesce(core.typeid('acc', decided_by), '') FROM ai.approvals WHERE core.typeid('apr', id) = $1";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Args(params (string Name, object? Value)[] args) => args.ToDictionary(a => a.Name, a => a.Value);

    // covers: AC-10, AC-11, AC-12
    [Fact]
    public async Task An_agents_bucket_delete_waits_and_a_developers_approval_deletes_it_as_that_person()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin, new { name = "photos", @public = true });
        await client.UploadAsync(key, project, Png);
        await client.UploadAsync(key, project, Png, fileName: "dog.png");
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.StorageRead, ApiScopes.StorageWrite]);
        await using var mcp = await host.McpAsync(agent, Cancel);

        var dry = await mcp.CallToolAsync("delete_bucket", Args(("bucket", "photos"), ("dry_run", true)), cancellationToken: Cancel);
        Assert.False(dry.IsError, dry.Text());
        Assert.Equal("pending", dry.Structured().GetProperty("result").GetProperty("pending_approval").GetProperty("status").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM ai.approvals", Cancel));

        var asked = await mcp.CallToolAsync("delete_bucket", Args(("bucket", "photos"), ("reason", "Old test data.")), cancellationToken: Cancel);
        Assert.False(asked.IsError, asked.Text());
        var approval = asked.Structured().GetProperty("pending_approval").GetProperty("id").GetString()!;
        var again = await mcp.CallToolAsync("delete_bucket", Args(("bucket", "photos")), cancellationToken: Cancel);
        Assert.Equal(approval, again.Structured().GetProperty("pending_approval").GetProperty("id").GetString());

        // Nothing is deleted yet; the person sees what goes.
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.buckets", Cancel));
        var seen = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/approvals/{approval}", developer, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("bucket_delete", seen.GetProperty("kind").GetString());
        Assert.Equal("Delete bucket photos", seen.GetProperty("title").GetString());
        Assert.Equal("Old test data.", seen.GetProperty("reason").GetString());
        Assert.Equal("mcp", seen.GetProperty("via").GetString());
        var preview = seen.GetProperty("preview");
        var lines = preview.GetProperty("lines").EnumerateArray().Select(l => l.GetString()).ToList();
        Assert.StartsWith("Delete bucket photos (bkt_", lines[0], StringComparison.Ordinal);
        Assert.Matches("^Its 2 files \\([0-9]+ B\\) are removed for good\\.$", lines[1]);
        Assert.True(preview.GetProperty("destructive").GetBoolean());
        Assert.Equal(["bucket photos"], preview.GetProperty("affects").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(["Links to its files stop working.", "It is public."], preview.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));

        // A dry run approve deletes nothing.
        var dryApprove = InProject(HttpMethod.Post, $"/v1/approvals/{approval}/approve", developer, project, new { });
        dryApprove.Headers.Add("Orvano-Dry-Run", "true");
        await JsonAsync(await client.SendAsync(dryApprove, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.buckets", Cancel));
        Assert.Equal("pending::", await ScalarAsync<string>(owner, Decision, Cancel, approval));

        var approved = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approval}/approve", developer, project, new { }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal("approved", approved.GetProperty("status").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.buckets", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.files", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'storage.delete_blobs'", Cancel));

        // bucket.deleted names the person and the approval.
        Assert.Equal($"account|{approval}", await ScalarAsync<string>(owner,
            "SELECT actor_type || '|' || (payload->>'approval_id') FROM core.outbox_events WHERE type = 'bucket.deleted'", Cancel));
        Assert.Equal($"account|{developer.AccountId}|{approval}", await ScalarAsync<string>(owner,
            "SELECT actor_type || '|' || core.typeid('acc', actor_id::uuid) || '|' || (diff->'before'->>'approval_id') FROM core.audit_events WHERE action = 'bucket.deleted'", Cancel));

        // A person's own delete keeps no approval_id in its event.
        await client.CreateBucketAsync(admin, project, new { name = "other" });
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, "/v1/storage/buckets/other", admin, project), Cancel)).StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'bucket.deleted' AND NOT payload ? 'approval_id'", Cancel));
    }

    // covers: AC-10, AC-12, AC-13
    [Fact]
    public async Task A_changed_gone_or_lost_bucket_approval_voids_heals_or_waits_and_never_deletes_twice()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        await client.CreateBucketAsync(admin, project, new { name = "gone" });
        await client.CreateBucketAsync(admin, project, new { name = "kept" });
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.StorageRead, ApiScopes.StorageWrite]);
        await host.Consumers().RunConsumerOnceAsync(Consumer, Cancel);

        // A person asking, a bad reason and an unknown bucket are refused and write nothing.
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/storage/buckets/photos/request_delete", admin, project, new { }), Cancel),
            HttpStatusCode.Forbidden, "auth.forbidden");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/storage/buckets/photos/request_delete", agent, json: new { reason = new string('r', 501) }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/storage/buckets/nothing/request_delete", agent, json: new { }), Cancel),
            HttpStatusCode.NotFound, "storage.bucket_not_found");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM ai.approvals", Cancel));

        // Files added after the request: the bucket is not what the person was shown.
        var changed = await AskAsync(client, agent, "photos");
        await client.UploadAsync(key, project, Png);
        var stale = await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{changed}/approve", admin, project, new { }), Cancel),
            HttpStatusCode.Conflict, "approval.stale");
        Assert.Contains("target_changed", stale.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(3L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.buckets", Cancel));

        // A person deletes the bucket first: approve answers 404 and leaves it pending; the delete's own event voids it.
        var gone = await AskAsync(client, agent, "gone");
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, "/v1/storage/buckets/gone", admin, project), Cancel)).StatusCode);
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{gone}/approve", admin, project, new { }), Cancel),
            HttpStatusCode.NotFound, "storage.bucket_not_found");
        Assert.Equal("pending::", await ScalarAsync<string>(owner, Decision, Cancel, gone));
        await RecheckAsync(host);
        Assert.Equal("voided:target_missing:", await ScalarAsync<string>(owner, Decision, Cancel, gone));
        Assert.Equal(1L, await ScalarAsync<long>(owner,
            "SELECT count(*) FROM core.audit_events WHERE action = 'approval.voided' AND actor_type = 'system'", Cancel));

        // The approve's own commit is lost after the delete committed: a second approve answers 404 without voiding, and
        // the delete's own event heals it to approved by the person.
        var lost = await AskAsync(client, agent, "kept");
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{lost}/approve", admin, project, new { }), Cancel), HttpStatusCode.OK, Cancel);
        await ExecuteAsync(owner, "UPDATE ai.approvals SET status = 'pending', decided_by = NULL, decided_at = NULL, note = NULL WHERE core.typeid('apr', id) = $1",
            Cancel, lost);
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{lost}/approve", admin, project, new { }), Cancel),
            HttpStatusCode.NotFound, "storage.bucket_not_found");
        Assert.Equal("pending::", await ScalarAsync<string>(owner, Decision, Cancel, lost));
        await RecheckAsync(host);
        Assert.Equal($"approved::{admin.AccountId}", await ScalarAsync<string>(owner, Decision, Cancel, lost));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.events WHERE type = 'bucket.deleted' AND payload ? 'approval_id'", Cancel));

        // A reject keeps the bucket.
        var rejected = await AskAsync(client, agent, "photos");
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{rejected}/reject", admin, project, new { }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.buckets WHERE name = 'photos'", Cancel));
    }

    // covers: AC-10, AC-11, AC-12, AC-13
    [Fact]
    public async Task An_agents_function_delete_waits_a_new_trigger_voids_it_and_an_approval_deletes_it_with_its_triggers()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        await client.CreateTriggerAsync(admin, project, new { kind = "cron", cron = "0 3 * * *" });
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.FunctionsRead, ApiScopes.FunctionsWrite]);
        await using var mcp = await host.McpAsync(agent, Cancel);

        var first = await mcp.CallToolAsync("delete_function", Args(("function", "hello")), cancellationToken: Cancel);
        Assert.False(first.IsError, first.Text());
        var changed = first.Structured().GetProperty("pending_approval").GetProperty("id").GetString()!;
        var seen = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/approvals/{changed}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("Delete function hello", seen.GetProperty("title").GetString());
        Assert.Equal("Its 0 deployments, 0 builds, 1 trigger and run history are removed for good.",
            seen.GetProperty("preview").GetProperty("lines")[1].GetString());
        Assert.Equal(["Its triggers stop firing."], seen.GetProperty("preview").GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));

        await client.CreateTriggerAsync(admin, project, new { kind = "cron", cron = "0 4 * * *" });
        var stale = await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{changed}/approve", admin, project, new { }), Cancel),
            HttpStatusCode.Conflict, "approval.stale");
        Assert.Contains("target_changed", stale.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM functions.functions", Cancel));

        var second = await mcp.CallToolAsync("delete_function", Args(("function", "hello")), cancellationToken: Cancel);
        var approval = second.Structured().GetProperty("pending_approval").GetProperty("id").GetString()!;
        Assert.NotEqual(changed, approval);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/approvals/{approval}/approve", admin, project, new { }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM functions.functions", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM functions.triggers", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.schedules WHERE name LIKE 'functions.trigger:%'", Cancel));
        Assert.Equal($"account|{approval}", await ScalarAsync<string>(owner,
            "SELECT actor_type || '|' || (payload->>'approval_id') FROM core.outbox_events WHERE type = 'function.deleted'", Cancel));
    }

    // covers: AC-14
    [Fact]
    public async Task Deletes_kept_with_people_refuse_an_agent()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Kept", Cancel);
        await client.CreateFunctionAsync(admin, project);
        await client.CreateBucketAsync(admin, project, new { name = "photos" });
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel,
            scopes: [ApiScopes.StorageRead, ApiScopes.StorageWrite, ApiScopes.FunctionsRead, ApiScopes.FunctionsWrite, "admin"]);
        foreach (var path in new[]
        {
            "/v1/storage/buckets/photos", "/v1/functions/hello", "/v1/secrets/API_KEY",
            "/v1/functions/hello/deployments/dep_00000000000000000000000000", "/v1/functions/hello/builds/bld_00000000000000000000000000",
        })
        {
            await ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Delete, path, agent), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        }

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM storage.buckets", Cancel));
    }

    private static async Task<string> AskAsync(HttpClient client, string agent, string bucket) =>
        (await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, $"/v1/storage/buckets/{bucket}/request_delete", agent, json: new { }), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("pending_approval").GetProperty("id").GetString()!;

    private static async Task RecheckAsync(OrvanoAppFactory host)
    {
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync(Consumer, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
    }
}
