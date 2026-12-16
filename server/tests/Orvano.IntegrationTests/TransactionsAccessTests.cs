using System.Net;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CliTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.TransactionsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0038: who may run a transaction (AC-11), the routes around it (AC-13), dry runs and idempotency (AC-12).</summary>
public sealed class TransactionsAccessTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object OneNote = new { steps = new[] { new { op = "create", table = "notes", data = new { title = "t" } } } };

    // covers: AC-11
    [Fact]
    public async Task Only_server_keys_and_agent_tokens_with_database_write_may_run_one()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["any"]));
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var (_, readOnly) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.DatabaseRead]);
        var cli = await client.CliLoginAsync(admin, Cancel);

        await ProblemAsync(await client.SendAsync(Tx(null, project, OneNote), Cancel), HttpStatusCode.Unauthorized, "auth.required");
        await ProblemAsync(await client.SendAsync(Tx(user.AccessToken, project, OneNote), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/default/transactions", admin, project, OneNote), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ProblemAsync(await client.SendAsync(WithCli(HttpMethod.Post, "/v1/db/default/transactions", cli.Token, OneNote, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ProblemAsync(await client.SendAsync(Tx(readOnly, project, OneNote), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");

        var (_, agentRead) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.read"]);
        await ProblemAsync(await client.SendAsync(Tx(agentRead, project, OneNote), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");

        // An agent without admin writes under the rules, as an agent; with admin it bypasses them.
        var (_, plain) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.write"]);
        var (_, full) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.write", "admin"]);
        Assert.Equal("create", (await client.RunTxAsync(plain, project, new { op = "create", table = "notes", data = new { title = "agent" } }))[0].GetProperty("op").GetString());
        await client.RunTxAsync(full, project, new { op = "create", table = "notes", data = new Dictionary<string, object?> { ["title"] = "admin", ["owner_id"] = user.UserId } });
        var underRules = await client.TxProblemAsync(plain, project, HttpStatusCode.BadRequest, "request.validation_failed",
            new { op = "create", table = "notes", data = new Dictionary<string, object?> { ["title"] = "x", ["owner_id"] = user.UserId } });
        Assert.Equal(["body steps[0].data.owner_id read_only"], Errors(underRules));
    }

    // covers: AC-11
    [Fact]
    public async Task An_agent_follows_its_issuer_role_and_its_dry_run_only_flag()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["any"]));
        var (member, grace) = await host.JoinAsync(admin, "developer", Cancel);
        var (_, token) = await client.IssueAgentTokenAsync(grace, project, Cancel, scopes: ["database.write"]);
        await client.RunTxAsync(token, project, new { op = "create", table = "notes", data = new { title = "by grace's agent" } });

        await JsonAsync(await client.SendAsync(Request(HttpMethod.Patch, $"/v1/members/{member}", admin, new { role = "viewer" }), Cancel), HttpStatusCode.OK, Cancel);
        await ProblemAsync(await client.SendAsync(Tx(token, project, OneNote), Cancel), HttpStatusCode.Forbidden, "auth.role_required");

        var (_, dry) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["database.write"], dryRunOnly: true);
        await ProblemAsync(await client.SendAsync(Tx(dry, project, OneNote), Cancel), HttpStatusCode.Forbidden, "agent_token.dry_run_only");
        var preview = Tx(dry, project, OneNote);
        preview.Headers.Add("Orvano-Dry-Run", "true");
        Assert.True((await JsonAsync(await client.SendAsync(preview, Cancel), HttpStatusCode.OK, Cancel)).GetProperty("dry_run").GetBoolean());
        Assert.Single(await client.ListAsync(key, project, "notes"));
    }

    // covers: AC-13
    [Fact]
    public async Task Other_methods_and_paths_stay_the_rows_api()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["any"]));
        var user = await client.SignedInUserAsync(key, project, Cancel);

        await client.RowsProblemAsync(Rows(HttpMethod.Get, "transactions", key, project), HttpStatusCode.NotFound, "db.table_not_found");
        await client.RowsProblemAsync(Rows(HttpMethod.Get, "transactions", user.AccessToken, project), HttpStatusCode.NotFound, "db.table_not_found");
        await client.RowsProblemAsync(Rows(HttpMethod.Get, "transactions", null, project), HttpStatusCode.NotFound, "db.table_not_found");
        await client.RowsProblemAsync(Rows(HttpMethod.Patch, "transactions/0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b", key, project, new { title = "x" }), HttpStatusCode.NotFound, "db.table_not_found");
        await client.RowsProblemAsync(Rows(HttpMethod.Delete, "transactions/0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b", key, project), HttpStatusCode.NotFound, "db.table_not_found");
        await client.RowsProblemAsync(Rows(HttpMethod.Post, "transactions/bulk", key, project, new { rows = new[] { new { title = "x" } } }), HttpStatusCode.NotFound, "db.table_not_found");
        // The Rows API has no PATCH or DELETE on /v1/db/default/{table}, so the bare path answers 405 as it did before.
        await ProblemAsync(await client.SendAsync(ContractCheck.Skip(Rows(HttpMethod.Patch, "transactions", key, project, new { title = "x" })), Cancel), HttpStatusCode.MethodNotAllowed, "route.method_not_allowed");
        await ProblemAsync(await client.SendAsync(ContractCheck.Skip(Rows(HttpMethod.Delete, "transactions", key, project)), Cancel), HttpStatusCode.MethodNotAllowed, "route.method_not_allowed");

        // POST is the transaction: a user token is refused, no credential needs one, and no CORS header is sent.
        var preflight = new HttpRequestMessage(HttpMethod.Options, "/v1/db/default/transactions");
        preflight.Headers.Add("Origin", "https://app.example.com");
        preflight.Headers.Add("Access-Control-Request-Method", "POST");
        var answer = await client.SendAsync(ContractCheck.Skip(preflight), Cancel);
        Assert.False(answer.Headers.Contains("Access-Control-Allow-Origin"));
        await ProblemAsync(await client.SendAsync(Tx(user.AccessToken, project, OneNote), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ProblemAsync(await client.SendAsync(Tx(null, project, OneNote), Cancel), HttpStatusCode.Unauthorized, "auth.required");
    }

    // covers: AC-10, AC-12
    [Fact]
    public async Task A_dry_run_reports_every_event_and_leaves_nothing_and_a_retry_replays()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Shop);
        var body = new
        {
            steps = new object[]
            {
                new { op = "create", table = "orders", @ref = "o", data = new { total = 2 } },
                new { op = "create_many", table = "order_items", rows = new[] { new Dictionary<string, object> { ["order_id"] = Ref("o"), ["sku"] = "a" }, new Dictionary<string, object> { ["order_id"] = Ref("o"), ["sku"] = "b" } } },
                new { op = "update", table = "orders", row_ref = "o", data = new { total = 3 } },
            },
        };

        var dry = Tx(key, project, body);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var envelope = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(envelope.GetProperty("dry_run").GetBoolean());
        Assert.Equal(3, envelope.GetProperty("result").GetProperty("results").GetArrayLength());
        Assert.Equal(["db.row.created", "db.row.created", "db.row.created", "db.row.updated"],
            envelope.GetProperty("effects").GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()));
        Assert.Empty(await client.ListAsync(key, project, "orders"));
        Assert.Empty(await OutboxAsync(owner, project));
        Assert.Empty(await AuditAsync(owner, project));

        HttpRequestMessage Keyed()
        {
            var request = Tx(key, project, body);
            request.Headers.Add("Idempotency-Key", "tx-1");
            return request;
        }

        var first = await client.SendAsync(Keyed(), Cancel);
        var firstBody = await first.Content.ReadAsStringAsync(Cancel);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var second = await client.SendAsync(Keyed(), Cancel);
        Assert.Equal("true", second.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal(firstBody, await second.Content.ReadAsStringAsync(Cancel));
        Assert.Single(await client.ListAsync(key, project, "orders"));
        Assert.Equal(4, (await OutboxAsync(owner, project)).Count);
        Assert.Equal(4, (await AuditAsync(owner, project)).Count);
    }

    // covers: AC-12
    [Fact]
    public async Task An_answer_too_big_to_store_replays_as_unavailable_without_running_again()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel, new Dictionary<string, string> { ["Api:Idempotency:MaxStoredBodyBytes"] = "64" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Shop);

        HttpRequestMessage Keyed()
        {
            var request = Tx(key, project, new { steps = new[] { new { op = "create", table = "orders", data = new { total = 1 } } } });
            request.Headers.Add("Idempotency-Key", "big");
            return request;
        }

        await JsonAsync(await client.SendAsync(Keyed(), Cancel), HttpStatusCode.OK, Cancel);
        await ProblemAsync(await client.SendAsync(Keyed(), Cancel), HttpStatusCode.Conflict, "idempotency.response_unavailable");
        Assert.Single(await client.ListAsync(key, project, "orders"));
    }
}
