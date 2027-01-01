using System.Net;
using Npgsql;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Ai.OAuth;
using static Orvano.IntegrationTests.AgentOAuthTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0063: the issuer ending, a deleted project and the daily trim (AC-18, AC-21).</summary>
public sealed class AgentOAuthLifecycleTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task PumpAsync(OrvanoAppFactory host, string consumer)
    {
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync(consumer, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
    }

    // covers: AC-18
    [Fact]
    public async Task A_code_approved_before_a_sign_out_everywhere_never_yields_a_live_token_whichever_runs_first()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, grace) = await host.JoinAsync(admin, "developer", Cancel);
        await host.Consumers().RunConsumerOnceAsync("ai_issuers", Cancel);

        var jobFirst = await client.ApprovedCodeAsync(grace, project, Cancel);
        var exchangeFirst = await client.ApprovedCodeAsync(grace, project, Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, "/v1/account/sessions", grace), Cancel)).StatusCode);

        // The exchange wins the race: the token is issued, then the job ends it.
        using (var issued = await client.ExchangeAsync(exchangeFirst.ClientId, exchangeFirst.Code, exchangeFirst.Verifier, Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        }

        await PumpAsync(host, "ai_issuers");
        Assert.Equal(["issuer_signed_out"], await ColumnAsync(owner, "SELECT revoked_reason FROM ai.agent_tokens", Cancel));

        // The job wins: it burned the code first.
        Assert.Equal(["used"], await ColumnAsync(owner, "SELECT CASE WHEN used_at IS NULL THEN 'unused' ELSE 'used' END FROM ai.oauth_codes WHERE agent_token_id IS NULL", Cancel));
        using var refused = await client.ExchangeAsync(jobFirst.ClientId, jobFirst.Code, jobFirst.Verifier, Cancel);
        var body = await JsonAsync(refused, HttpStatusCode.BadRequest, Cancel);
        Assert.Equal("invalid_grant", body.GetProperty("error").GetString());
        Assert.Equal(["0"], await ColumnAsync(owner, "SELECT count(*)::text FROM ai.agent_tokens WHERE revoked_at IS NULL", Cancel));
    }

    // covers: AC-21
    [Fact]
    public async Task Deleting_a_project_forgets_its_codes()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var gone = await client.CreateProjectIdAsync(admin, "Gone", Cancel);
        var kept = await client.CreateProjectIdAsync(admin, "Kept", Cancel);
        await host.Consumers().RunConsumerOnceAsync("ai_projects", Cancel);
        await client.ApprovedCodeAsync(admin, gone, Cancel);
        await client.ApprovedCodeAsync(admin, kept, Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{gone}", admin), Cancel)).StatusCode);
        await PumpAsync(host, "ai_projects");
        Assert.Equal([kept], await ColumnAsync(owner, "SELECT core.typeid('prj', project_id) FROM ai.oauth_codes", Cancel));
    }

    // covers: AC-7, AC-9, AC-21
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sign_in_that_starts_while_its_client_is_deleted_is_kept_or_refused_never_lost(bool trim)
    {
        var (host, owner, _) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Ai:OAuth:Clients:MaxUnused"] = "100" });
        await using var _h = host;
        using var client = host.Client();
        var clientId = await client.RegisterAsync(Cancel, "Old");
        await ExecuteAsync(owner, $"""
            UPDATE ai.oauth_clients SET created_at = now() - interval '2 days';
            INSERT INTO ai.oauth_clients (id, kind, client_id, name, redirect_uris, created_ip, created_at, updated_at)
            SELECT gen_random_uuid(), 'registered', 'oac_' || lpad(g::text, 26, '0'), 'Filler', ARRAY['{RedirectUri}'], '192.0.2.1', now(), now()
            FROM generate_series(1, 99) g;
            CREATE FUNCTION ai.test_hold() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN PERFORM pg_advisory_xact_lock(4711); RETURN NULL; END';
            CREATE TRIGGER test_hold BEFORE DELETE ON ai.oauth_clients FOR EACH STATEMENT EXECUTE FUNCTION ai.test_hold();
            """, Cancel);

        // The delete stops right after its statement began, and the sign in runs while it waits.
        await using var gate = new NpgsqlConnection(owner);
        await gate.OpenAsync(Cancel);
        await RunAsync("SELECT pg_advisory_lock(4711)");
        Task deleting;
        if (trim)
        {
            await host.EnqueueJobAsync(OAuthJobs.Trim, NoPayload.Value, Cancel);
            deleting = host.Jobs().RunJobsOnceAsync(Cancel);
        }
        else
        {
            deleting = client.RegisterAsync(Cancel, "New");
        }

        await WaitAsync("SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND objid = 4711 AND NOT granted", () => deleting.IsCompleted);
        var authorizing = client.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge), Cancel);
        await WaitAsync("SELECT count(*) FROM pg_locks WHERE locktype = 'transactionid' AND NOT granted", () => false,
            orElse: () => authorizing.IsCompleted);
        await RunAsync("SELECT pg_advisory_unlock(4711)");
        await deleting;
        using var answer = await authorizing;

        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        var started = HandleOf(answer) is not null;
        Assert.Equal(started ? 1 : 0, await ScalarAsync<long>(owner, "SELECT count(*) FROM ai.oauth_requests", Cancel));
        Assert.Equal(started ? 1 : 0, await ScalarAsync<long>(owner, $"SELECT count(*) FROM ai.oauth_clients WHERE client_id = '{clientId}'", Cancel));
        Assert.EndsWith(started ? "/console/authorize/" : "/console/authorize/#error=invalid_client", answer.Headers.Location!.ToString(), StringComparison.Ordinal);

        async Task RunAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, gate);
            await command.ExecuteNonQueryAsync(Cancel);
        }

        async Task WaitAsync(string count, Func<bool> failed, Func<bool>? orElse = null)
        {
            for (var i = 0; orElse?.Invoke() != true && await ScalarAsync<long>(owner, count, Cancel) == 0; i++)
            {
                Assert.True(i < 400 && !failed(), "The statement never waited.");
                await Task.Delay(25, Cancel);
            }
        }
    }

    // covers: AC-21
    [Fact]
    public async Task The_trim_removes_old_requests_codes_and_clients_with_no_event()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        // A used client with its token, an unused client, an unused client with a pending request, a fresh one.
        var (used, code, verifier) = await client.ApprovedCodeAsync(admin, project, Cancel);
        using (var issued = await client.ExchangeAsync(used, code, verifier, Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        }

        var unused = await client.RegisterAsync(Cancel, "Unused");
        var (pending, _) = await client.PendingAsync(Cancel);
        var fresh = await client.RegisterAsync(Cancel, "Fresh");
        await ExecuteAsync(owner, $"UPDATE ai.oauth_clients SET created_at = now() - interval '2 days' WHERE client_id IN ('{unused}', '{pending}', '{used}')", Cancel);

        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        await host.EnqueueJobAsync(OAuthJobs.Trim, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(new[] { used, pending, fresh }.Order(StringComparer.Ordinal),
            await ColumnAsync(owner, "SELECT client_id FROM ai.oauth_clients ORDER BY client_id COLLATE \"C\"", Cancel));
        Assert.Equal(["2", "1"], [
            (await ColumnAsync(owner, "SELECT count(*)::text FROM ai.oauth_requests", Cancel)).Single(),
            (await ColumnAsync(owner, "SELECT count(*)::text FROM ai.oauth_codes", Cancel)).Single()]);

        // A day past their ends, requests and codes go; a used client idle past 90 days goes, its token keeping a null name.
        await ExecuteAsync(owner, "UPDATE ai.oauth_requests SET expires_at = now() - interval '25 hours'", Cancel);
        await ExecuteAsync(owner, "UPDATE ai.oauth_codes SET expires_at = now() - interval '25 hours'", Cancel);
        await ExecuteAsync(owner, $"UPDATE ai.oauth_clients SET created_at = now() - interval '100 days', last_used_at = now() - interval '91 days' WHERE client_id = '{used}'", Cancel);
        await host.EnqueueJobAsync(OAuthJobs.Trim, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(["Fresh"], await ColumnAsync(owner, "SELECT name FROM ai.oauth_clients", Cancel));
        Assert.Empty(await ColumnAsync(owner, "SELECT 1::text FROM ai.oauth_requests", Cancel));
        Assert.Empty(await ColumnAsync(owner, "SELECT 1::text FROM ai.oauth_codes", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));

        using var list = await client.SendAsync(InProject(HttpMethod.Get, "/v1/agent_tokens", admin, project), Cancel);
        var token = (await JsonAsync(list, HttpStatusCode.OK, Cancel)).GetProperty("data")[0];
        Assert.Equal(System.Text.Json.JsonValueKind.Null, token.GetProperty("oauth_client").GetProperty("name").ValueKind);
    }
}
