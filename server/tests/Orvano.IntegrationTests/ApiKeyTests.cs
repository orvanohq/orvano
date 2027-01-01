// Request bodies are written inline so each test reads as the call it makes.
#pragma warning disable CA1861

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Creating, reading, renaming and revoking keys (spec 0013, AC-1 to AC-6, AC-14, AC-16, AC-17).</summary>
public sealed class ApiKeyEndpointsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_create_answers_the_secret_once_and_stores_only_its_hash_and_hint_with_its_event_and_audit_row()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        using var response = await client.SendAsync(InProject(HttpMethod.Post, "/v1/api_keys", admin, project,
            new { name = " Backend ", scopes = new[] { "storage.write", "auth.read", "storage.write" } }), Cancel);
        var body = await JsonAsync(response, HttpStatusCode.Created, Cancel);
        var id = body.GetProperty("id").GetString()!;
        var secret = body.GetProperty("secret").GetString()!;

        Assert.Matches(SecretPattern, secret);
        Assert.Equal($"/v1/api_keys/{id}", response.Headers.Location?.OriginalString);
        Assert.Equal("Backend", body.GetProperty("name").GetString());
        Assert.Equal(["auth.read", "storage.write"], body.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal("live", body.GetProperty("status").GetString());
        Assert.Equal(secret[^4..], body.GetProperty("secret_hint").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("expires_at").ValueKind);

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
        Assert.Equal([hash], await ColumnAsync(owner, "SELECT encode(secret_hash, 'hex') FROM projects.api_keys", Cancel));
        Assert.Equal(["Backend"], await ColumnAsync(owner, "SELECT payload->>'name' FROM core.outbox_events WHERE type = 'api_key.created'", Cancel));
        Assert.Equal([secret[^4..]], await ColumnAsync(owner, "SELECT diff->'after'->>'secret_hint' FROM core.audit_events WHERE action = 'api_key.created'", Cancel));

        var read = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/api_keys/{id}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(read.TryGetProperty("secret", out _));
    }

    [Fact]
    public async Task Bad_names_scopes_and_expiries_are_refused_on_their_field()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        async Task<JsonElement> RefusedAsync(object body, string field)
        {
            // Some bodies break the contract on purpose (an unknown scope).
            var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(InProject(HttpMethod.Post, "/v1/api_keys", admin, project, body)), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
            var error = problem.GetProperty("errors").EnumerateArray().Single(e => e.GetProperty("field").GetString() == field);
            return error;
        }

        await RefusedAsync(new { name = "  ", scopes = new[] { "auth.read" } }, "name");
        await RefusedAsync(new { name = new string('a', 64), scopes = new[] { "auth.read" } }, "name");
        await RefusedAsync(new { name = "K", scopes = Array.Empty<string>() }, "scopes");
        var unknown = await RefusedAsync(new { name = "K", scopes = new[] { "auth.read", "nope.read", "admin" } }, "scopes");
        Assert.Contains("nope.read", unknown.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Contains("admin", unknown.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await RefusedAsync(new { name = "K", scopes = new[] { "auth.read" }, expires_at = DateTimeOffset.UtcNow.AddMinutes(-1) }, "expires_at");
        await RefusedAsync(new { name = "K", scopes = new[] { "auth.read" }, expires_at = DateTimeOffset.UtcNow.AddYears(10).AddDays(1) }, "expires_at");
    }

    [Fact]
    public async Task The_limit_holds_with_two_creates_at_once_and_revoked_keys_do_not_count()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Projects:MaxApiKeysPerProject"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (first, _) = await client.CreateKeyAsync(admin, project, Cancel);

        var a = client.SendAsync(InProject(HttpMethod.Post, "/v1/api_keys", admin, project, new { name = "A", scopes = new[] { "auth.read" } }), Cancel);
        var b = client.SendAsync(InProject(HttpMethod.Post, "/v1/api_keys", admin, project, new { name = "B", scopes = new[] { "auth.read" } }), Cancel);
        var statuses = (await Task.WhenAll(a, b)).Select(r => r.StatusCode).Order().ToList();
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], statuses);
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.api_keys", Cancel));

        var limit = await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/api_keys", admin, project, new { name = "C", scopes = new[] { "auth.read" } }), Cancel), HttpStatusCode.Conflict, "api_key.limit_reached");
        Assert.Contains("2 live", limit.GetProperty("detail").GetString(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{first.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);
        await client.CreateKeyAsync(admin, project, Cancel, name: "C");
    }

    [Fact]
    public async Task Status_list_and_get_follow_the_clock_and_revoked_wins()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        var (expiring, _) = await client.CreateKeyAsync(admin, project, Cancel, name: "Expiring", expiresAt: clock.GetUtcNow().AddHours(1));
        var (revoked, _) = await client.CreateKeyAsync(admin, project, Cancel, name: "Revoked", expiresAt: clock.GetUtcNow().AddHours(1));
        var (forever, _) = await client.CreateKeyAsync(admin, project, Cancel, name: "Forever");
        var revokedId = revoked.GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{revokedId}", admin, project), Cancel)).StatusCode);

        clock.Advance(TimeSpan.FromHours(2));
        var live = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/api_keys", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["Forever"], live.GetProperty("data").EnumerateArray().Select(k => k.GetProperty("name").GetString()));

        var all = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/api_keys?status=all", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["Forever:live", "Revoked:revoked", "Expiring:expired"],
            all.GetProperty("data").EnumerateArray().Select(k => $"{k.GetProperty("name").GetString()}:{k.GetProperty("status").GetString()}"));

        var one = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/api_keys/{expiring.GetProperty("id").GetString()}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("expired", one.GetProperty("status").GetString());
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/api_keys/{forever.GetProperty("id").GetString()}", admin, other), Cancel), HttpStatusCode.NotFound, "api_key.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(InProject(HttpMethod.Get, "/v1/api_keys?status=dead", admin, project)), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
    }

    [Fact]
    public async Task A_rename_writes_its_event_only_when_the_name_changes_and_never_touches_a_key_that_is_not_live()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (key, _) = await client.CreateKeyAsync(admin, project, Cancel, name: "Old");
        var path = $"/v1/api_keys/{key.GetProperty("id").GetString()}";

        var renamed = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, path, admin, project, new { name = "New" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("New", renamed.GetProperty("name").GetString());
        Assert.Equal(["Old>New"], await ColumnAsync(owner, "SELECT (payload->>'previous_name') || '>' || (payload->>'name') FROM core.outbox_events WHERE type = 'api_key.renamed'", Cancel));
        Assert.Equal(["Old>New"], await ColumnAsync(owner, "SELECT (diff->'before'->>'name') || '>' || (diff->'after'->>'name') FROM core.audit_events WHERE action = 'api_key.renamed'", Cancel));

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(InProject(HttpMethod.Patch, path, admin, project, new { name = " New " }), Cancel)).StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'api_key.renamed'", Cancel));

        await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(InProject(HttpMethod.Patch, path, admin, project, new { scopes = new[] { "auth.write" } })), Cancel), HttpStatusCode.BadRequest, "request.unknown_field");

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, path, admin, project), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Patch, path, admin, project, new { name = "Again" }), Cancel), HttpStatusCode.Conflict, "api_key.not_live");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Patch, path, admin, project, new { }), Cancel), HttpStatusCode.Conflict, "api_key.not_live");
    }

    [Fact]
    public async Task A_revoke_refuses_the_very_next_call_writes_once_and_keeps_the_row()
    {
        var (host, owner, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (key, secret) = await client.CreateKeyAsync(admin, project, Cancel);
        var path = $"/v1/api_keys/{key.GetProperty("id").GetString()}";
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret), Cancel)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, path, admin, project), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret), Cancel), HttpStatusCode.Unauthorized, "api_key.revoked");
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, path, admin, project), Cancel)).StatusCode);

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'api_key.revoked'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'api_key.revoked' AND diff->'before'->'revoked_at' = 'null'::jsonb", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.api_keys WHERE revoked_at IS NOT NULL", Cancel));
    }

    [Fact]
    public async Task The_calling_key_reads_itself_and_nobody_else_may()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (key, secret) = await client.CreateKeyAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);

        var self = await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(key.GetProperty("id").GetString(), self.GetProperty("id").GetString());
        Assert.Equal(project, self.GetProperty("project_id").GetString());
        Assert.False(self.TryGetProperty("secret", out _));
        Assert.DoesNotContain(secret, self.GetRawText(), StringComparison.Ordinal);

        await ApiTestHost.ProblemAsync(await client.GetAsync("/v1/api_key", Cancel), HttpStatusCode.Unauthorized, "auth.required");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/api_key", admin, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
    }

    [Fact]
    public async Task A_retried_create_makes_no_second_key_and_a_dry_run_shows_no_secret_and_leaves_no_row()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        HttpRequestMessage Create(string idempotencyKey)
        {
            var request = InProject(HttpMethod.Post, "/v1/api_keys", admin, project, new { name = "K", scopes = new[] { "auth.read" } });
            request.Headers.Add("Idempotency-Key", idempotencyKey);
            return request;
        }

        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Create("once"), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Create("once"), Cancel), HttpStatusCode.Conflict, "idempotency.response_unavailable");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.api_keys", Cancel));

        var dry = InProject(HttpMethod.Post, "/v1/api_keys", admin, project, new { name = "Dry", scopes = new[] { "auth.read" } });
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var result = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("result").GetProperty("secret").ValueKind);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.api_keys", Cancel));
    }

    [Fact]
    public async Task A_viewer_reads_keys_but_changes_none()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (key, _) = await client.CreateKeyAsync(admin, project, Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        var path = $"/v1/api_keys/{key.GetProperty("id").GetString()}";

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(InProject(HttpMethod.Get, "/v1/api_keys", viewer, project), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(InProject(HttpMethod.Get, path, viewer, project), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/api_keys", viewer, project, new { name = "K", scopes = new[] { "auth.read" } }), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, path, viewer, project), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, $"{path}/roll", viewer, project, new { }), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
    }

    [Fact]
    public async Task Deleting_a_project_removes_its_keys_counts_them_and_its_secrets_stop_working()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (key, secret) = await client.CreateKeyAsync(admin, project, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/api_keys/{key.GetProperty("id").GetString()}/roll", admin, project, new { grace_period_seconds = 3600 }), Cancel), HttpStatusCode.Created, Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.api_keys", Cancel));
        Assert.Equal(["2"], await ColumnAsync(owner, "SELECT diff->'before'->>'api_keys' FROM core.audit_events WHERE action = 'project.deleted'", Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret), Cancel), HttpStatusCode.Unauthorized, "api_key.invalid");
    }
}

/// <summary>Rolling a key (spec 0013, AC-7).</summary>
public sealed class ApiKeyRollTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> RollAsync(HttpClient client, TestSession session, string project, string id, object body) =>
        client.SendAsync(InProject(HttpMethod.Post, $"/v1/api_keys/{id}/roll", session, project, body), Cancel);

    [Fact]
    public async Task A_roll_copies_name_scopes_and_lifetime_and_the_old_key_works_until_its_grace_ends()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartWithProbesAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (old, oldSecret) = await client.CreateKeyAsync(admin, project, Cancel, scopes: ["auth.read", "database.write"], expiresAt: clock.GetUtcNow().AddDays(30));
        var oldId = old.GetProperty("id").GetString()!;
        clock.Advance(TimeSpan.FromDays(1));

        using var response = await RollAsync(client, admin, project, oldId, new { grace_period_seconds = 3600 });
        var successor = await JsonAsync(response, HttpStatusCode.Created, Cancel);
        var newSecret = successor.GetProperty("secret").GetString()!;
        Assert.Matches(SecretPattern, newSecret);
        Assert.Equal($"/v1/api_keys/{successor.GetProperty("id").GetString()}", response.Headers.Location?.OriginalString);
        Assert.Equal("Backend", successor.GetProperty("name").GetString());
        Assert.Equal(["auth.read", "database.write"], successor.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()));
        var lifetime = successor.GetProperty("expires_at").GetDateTimeOffset() - successor.GetProperty("created_at").GetDateTimeOffset();
        Assert.Equal(TimeSpan.FromDays(30), lifetime);

        var after = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/api_keys/{oldId}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(successor.GetProperty("id").GetString(), after.GetProperty("rolled_to_id").GetString());
        Assert.Equal(clock.GetUtcNow().AddHours(1), after.GetProperty("expires_at").GetDateTimeOffset(), TimeSpan.FromMilliseconds(1));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'api_key.rolled'", Cancel));
        Assert.Equal([oldId], await ColumnAsync(owner, "SELECT payload->>'rolled_from_id' FROM core.outbox_events WHERE type = 'api_key.created' AND payload->>'rolled_from_id' IS NOT NULL", Cancel));

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", oldSecret), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", newSecret), Cancel)).StatusCode);
        clock.Advance(TimeSpan.FromHours(1));
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", oldSecret), Cancel), HttpStatusCode.Unauthorized, "api_key.expired");
    }

    [Fact]
    public async Task Grace_zero_ends_the_old_key_at_once_a_sooner_expiry_is_kept_and_no_expiry_rolls_to_none()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var (now, nowSecret) = await client.CreateKeyAsync(admin, project, Cancel, name: "Now");
        var rolled = await JsonAsync(await RollAsync(client, admin, project, now.GetProperty("id").GetString()!, new { grace_period_seconds = 0 }), HttpStatusCode.Created, Cancel);
        Assert.Equal(JsonValueKind.Null, rolled.GetProperty("expires_at").ValueKind);
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", nowSecret), Cancel), HttpStatusCode.Unauthorized, "api_key.expired");

        var soon = clock.GetUtcNow().AddMinutes(10);
        var (soonKey, _) = await client.CreateKeyAsync(admin, project, Cancel, name: "Soon", expiresAt: soon);
        await JsonAsync(await RollAsync(client, admin, project, soonKey.GetProperty("id").GetString()!, new { grace_period_seconds = 86400 }), HttpStatusCode.Created, Cancel);
        var kept = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/api_keys/{soonKey.GetProperty("id").GetString()}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(soon, kept.GetProperty("expires_at").GetDateTimeOffset(), TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task A_key_rolls_once_a_dead_key_never_and_a_full_project_still_rolls()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Projects:MaxApiKeysPerProject"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (key, _) = await client.CreateKeyAsync(admin, project, Cancel);
        var id = key.GetProperty("id").GetString()!;

        var successor = await JsonAsync(await RollAsync(client, admin, project, id, new { }), HttpStatusCode.Created, Cancel);
        await ApiTestHost.ProblemAsync(await RollAsync(client, admin, project, id, new { }), HttpStatusCode.Conflict, "api_key.already_rolled");

        // The old key is still in its grace period, so the project holds two live keys over a limit of one.
        await ApiTestHost.ProblemAsync(await RollAsync(client, admin, project, successor.GetProperty("id").GetString()!, new { }), HttpStatusCode.Conflict, "api_key.limit_reached");

        var successorId = successor.GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{id}", admin, project), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{successorId}", admin, project), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await RollAsync(client, admin, project, successorId, new { }), HttpStatusCode.Conflict, "api_key.not_live");
        await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(InProject(HttpMethod.Post, $"/v1/api_keys/{successorId}/roll", admin, project, new { grace_period_seconds = 604801 })), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
    }

    [Fact]
    public async Task Two_rolls_at_once_give_one_new_key()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (key, _) = await client.CreateKeyAsync(admin, project, Cancel);
        var id = key.GetProperty("id").GetString()!;

        var responses = await Task.WhenAll(RollAsync(client, admin, project, id, new { }), RollAsync(client, admin, project, id, new { }));
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], responses.Select(r => r.StatusCode).Order());
        await ApiTestHost.ProblemAsync(responses.Single(r => r.StatusCode == HttpStatusCode.Conflict), HttpStatusCode.Conflict, "api_key.already_rolled");
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.api_keys", Cancel));
    }
}

/// <summary>Signing in by key, its refusals, the limiter and the touch (spec 0013, AC-8 to AC-10, AC-15).</summary>
public sealed class ApiKeyIdentifyTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_live_key_runs_as_itself_in_its_project_and_names_itself_on_what_it_writes()
    {
        var (host, owner, admin) = await StartWithProbesAsync(postgres, Cancel, new Dictionary<string, string> { ["Api:RateLimits:Server"] = "777" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (key, secret) = await client.CreateKeyAsync(admin, project, Cancel, scopes: ["database.read", "database.write"]);
        var id = key.GetProperty("id").GetString()!;

        using var response = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/read", secret), Cancel);
        var me = await JsonAsync(response, HttpStatusCode.OK, Cancel);
        Assert.Equal("ApiKey", me.GetProperty("actor_type").GetString());
        Assert.Equal(Orvano.Wire.Ids.ApiKeyId.Parse(id, null).Value, me.GetProperty("actor_id").GetGuid());
        Assert.Equal("Backend", me.GetProperty("actor_name").GetString());
        Assert.Equal(project, me.GetProperty("project_id").GetString());
        Assert.NotNull(me.GetProperty("organization_id").GetString());
        Assert.Equal("777", response.Headers.GetValues("RateLimit-Limit").Single());

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Post, "/v1/test/keys/write", secret, json: new { }), Cancel)).StatusCode);
        Assert.Equal([$"api_key:{Orvano.Wire.Ids.ApiKeyId.Parse(id, null).Value}"], await ColumnAsync(owner, "SELECT actor_type || ':' || actor_id FROM core.outbox_events WHERE type = 'probe.noted'", Cancel));
    }

    [Fact]
    public async Task Each_refused_key_answers_its_own_code_with_the_challenge_and_the_handler_does_not_run()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartWithProbesAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (revoked, revokedSecret) = await client.CreateKeyAsync(admin, project, Cancel, name: "Revoked");
        var (_, expiredSecret) = await client.CreateKeyAsync(admin, project, Cancel, name: "Expired", expiresAt: clock.GetUtcNow().AddMinutes(1));
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{revoked.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);
        clock.Advance(TimeSpan.FromMinutes(2));

        async Task RefusedAsync(string secret, string code)
        {
            using var response = await client.SendAsync(WithKey(HttpMethod.Post, "/v1/test/keys/write", secret, json: new { }), Cancel);
            await ApiTestHost.ProblemAsync(response, HttpStatusCode.Unauthorized, code);
            Assert.Equal("Bearer error=\"invalid_token\"", response.Headers.WwwAuthenticate.ToString());
        }

        await RefusedAsync("ork_short", "api_key.invalid");
        await RefusedAsync("ork_" + new string('0', 48), "api_key.invalid");
        await RefusedAsync(revokedSecret, "api_key.revoked");
        await RefusedAsync(expiredSecret, "api_key.expired");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'probe.noted'", Cancel));

        var expired = await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", expiredSecret), Cancel), HttpStatusCode.Unauthorized, "api_key.expired");
        Assert.Contains("expired at", expired.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // An anonymous endpoint never reads the key.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/open", "ork_short"), Cancel)).StatusCode);
    }

    [Fact]
    public async Task The_scheme_is_read_in_any_case_two_headers_are_no_key_and_a_session_wins()
    {
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, secret) = await client.CreateKeyAsync(admin, project, Cancel);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret, scheme: "bEaReR"), Cancel)).StatusCode);

        var twice = WithKey(HttpMethod.Get, "/v1/api_key", secret);
        twice.Headers.TryAddWithoutValidation("Authorization", $"Bearer {secret}");
        await ApiTestHost.ProblemAsync(await client.SendAsync(twice, Cancel), HttpStatusCode.Unauthorized, "auth.required");

        var both = InProject(HttpMethod.Get, "/v1/api_key", admin, project);
        both.Headers.TryAddWithoutValidation("Authorization", $"Bearer {secret}");
        await ApiTestHost.ProblemAsync(await client.SendAsync(both, Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
    }

    [Fact]
    public async Task Sixty_unknown_keys_from_one_address_lock_out_its_slash_64_for_the_rest_of_the_minute_only()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 2, 12, 0, 10, TimeSpan.Zero));
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (revoked, revokedSecret) = await client.CreateKeyAsync(admin, project, Cancel, name: "Revoked");
        var (_, good) = await client.CreateKeyAsync(admin, project, Cancel, name: "Good");
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{revoked.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);

        const string Peer = "2001:db8:1:2::10";
        for (var i = 0; i < 70; i++)
        {
            // Revoked keys and good keys never count.
            await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", revokedSecret, peer: Peer), Cancel), HttpStatusCode.Unauthorized, "api_key.revoked");
        }

        for (var i = 0; i < 60; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", good, peer: Peer), Cancel)).StatusCode);
            await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", "ork_" + new string('1', 48), peer: Peer), Cancel), HttpStatusCode.Unauthorized, "api_key.invalid");
        }

        // A key this process accepted passes (spec 0101, AC-1). One it does not know, as after a restart, is locked out
        // with the rest, although it is good.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", good, peer: Peer), Cancel)).StatusCode);
        var limiter = host.Services.GetRequiredKeyedService<RejectionLimiter>(RejectionLimiter.ApiKeys);
        limiter.Forget(UserTestSupport.Sha256(good));
        using var limited = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", good, peer: "2001:db8:1:2::99"), Cancel);
        await ApiTestHost.ProblemAsync(limited, HttpStatusCode.TooManyRequests, "api_key.lookups_limited");
        Assert.Equal("50", limited.Headers.GetValues("Retry-After").Single());

        // A wrong form is still answered as invalid and costs nothing; another /64 is untouched.
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", "ork_bad", peer: Peer), Cancel), HttpStatusCode.Unauthorized, "api_key.invalid");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", good, peer: "2001:db8:1:3::1"), Cancel)).StatusCode);

        // That answer made the process know it again; forgotten once more, only the end of the minute lets it in.
        limiter.Forget(UserTestSupport.Sha256(good));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", good, peer: Peer), Cancel)).StatusCode);
    }

    [Fact]
    public async Task The_database_down_during_a_lookup_answers_service_unavailable()
    {
        var (host, owner, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, secret) = await client.CreateKeyAsync(admin, project, Cancel);
        var app = host.Services.GetRequiredService<Orvano.Infrastructure.Database.DatabaseLogins>().AppUser;
        await ExecuteAsync(owner, $"REVOKE EXECUTE ON FUNCTION projects.find_api_key(bytea) FROM PUBLIC, \"{app}\"", Cancel);

        using var response = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret), Cancel);
        await ApiTestHost.ProblemAsync(response, HttpStatusCode.ServiceUnavailable, "service.unavailable");
        Assert.Equal("5", response.Headers.GetValues("Retry-After").Single());
        Assert.Contains(host.Logs.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error && e.Message.StartsWith("An API key could not be checked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Last_used_is_written_at_most_every_interval_even_when_a_later_step_refuses_and_never_for_a_refused_key()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartWithProbesAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (key, secret) = await client.CreateKeyAsync(admin, project, Cancel, scopes: ["auth.read"]);
        var id = Orvano.Wire.Ids.ApiKeyId.Parse(key.GetProperty("id").GetString()!, null).Value;
        async Task<string?> LastUsedAsync() =>
            (await ColumnAsync(owner, $"SELECT coalesce(to_char(last_used_at AT TIME ZONE 'UTC', 'HH24:MI:SS'), 'never') || '|' || updated_at::text FROM projects.api_keys WHERE id = '{id}'", Cancel)).Single();

        var before = await LastUsedAsync();
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        // A missing scope refuses the call, and the key was still used.
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/read", secret), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");
        var first = await LastUsedAsync();
        Assert.NotEqual(before, first);
        Assert.Equal(before!.Split('|')[1], first!.Split('|')[1]);

        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret), Cancel)).StatusCode);
        Assert.Equal(first, await LastUsedAsync());

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret), Cancel)).StatusCode);
        var third = await LastUsedAsync();
        Assert.NotEqual(first, third);
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{key.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);
        var revoked = await LastUsedAsync();
        clock.Advance(TimeSpan.FromMinutes(10));
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret), Cancel), HttpStatusCode.Unauthorized, "api_key.revoked");
        Assert.Equal(revoked, await LastUsedAsync());
    }

    [Fact]
    public async Task The_touch_skips_a_key_row_another_change_holds_instead_of_waiting()
    {
        var (host, owner, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (key, secret) = await client.CreateKeyAsync(admin, project, Cancel);
        var id = Orvano.Wire.Ids.ApiKeyId.Parse(key.GetProperty("id").GetString()!, null).Value;

        await using var connection = new Npgsql.NpgsqlConnection(owner);
        await connection.OpenAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        await using (var hold = new Npgsql.NpgsqlCommand($"SELECT 1 FROM projects.api_keys WHERE id = '{id}' FOR NO KEY UPDATE", connection, transaction))
        {
            await hold.ExecuteNonQueryAsync(Cancel);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret), timeout.Token)).StatusCode);
        await transaction.RollbackAsync(Cancel);
        Assert.Equal(["never"], await ColumnAsync(owner, $"SELECT coalesce(last_used_at::text, 'never') FROM projects.api_keys WHERE id = '{id}'", Cancel));
    }
}

/// <summary>The key instruments (spec 0013, AC-21) and a touch that fails (AC-15).</summary>
public sealed class ApiKeyMetricsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Creates_rolls_revokes_refusals_and_scope_denials_are_counted()
    {
        var measured = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name.StartsWith("orvano.api_keys.", StringComparison.Ordinal) || instrument.Name == "orvano.auth.scope_denied")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.Start();

        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Metrics project", Cancel);
        var (key, secret) = await client.CreateKeyAsync(admin, project, Cancel, scopes: ["auth.read"]);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/api_keys/{key.GetProperty("id").GetString()}/roll", admin, project, new { grace_period_seconds = 0 }), Cancel), HttpStatusCode.Created, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret), Cancel), HttpStatusCode.Unauthorized, "api_key.expired");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", "ork_bad"), Cancel), HttpStatusCode.Unauthorized, "api_key.invalid");
        var (other, otherSecret) = await client.CreateKeyAsync(admin, project, Cancel, scopes: ["auth.read"], name: "Other");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/read", otherSecret), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{other.GetProperty("id").GetString()}", admin, project), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", otherSecret), Cancel), HttpStatusCode.Unauthorized, "api_key.revoked");

        // The listener hears every host in the process, so the checks ask only that each measurement was made.
        Assert.Contains("orvano.api_keys.created rolled=false", measured);
        Assert.Contains("orvano.api_keys.created rolled=true", measured);
        Assert.Contains("orvano.api_keys.revoked", measured);
        Assert.Contains("orvano.api_keys.rejected reason=expired", measured);
        Assert.Contains("orvano.api_keys.rejected reason=invalid", measured);
        Assert.Contains("orvano.api_keys.rejected reason=revoked", measured);
        Assert.Contains("orvano.auth.scope_denied scope=database.read", measured);
    }

    [Fact]
    public async Task A_key_refused_by_the_lookup_limiter_is_counted_as_limited()
    {
        var measured = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "orvano.api_keys.rejected")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.Start();

        // A fixed clock keeps the 61 lookups inside one limiter window.
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 2, 12, 0, 10, TimeSpan.Zero));
        var (host, _, _) = await StartWithProbesAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();

        const string Peer = "2001:db8:5:6::10";
        for (var i = 0; i < 60; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", "ork_" + new string('1', 48), peer: Peer), Cancel), HttpStatusCode.Unauthorized, "api_key.invalid");
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", "ork_" + new string('1', 48), peer: Peer), Cancel), HttpStatusCode.TooManyRequests, "api_key.lookups_limited");

        Assert.Contains("orvano.api_keys.rejected reason=limited", measured);
    }

    [Fact]
    public async Task A_touch_that_fails_logs_a_warning_and_the_call_still_answers()
    {
        var (host, owner, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, secret) = await client.CreateKeyAsync(admin, project, Cancel);
        var app = host.Services.GetRequiredService<Orvano.Infrastructure.Database.DatabaseLogins>().AppUser;
        await ExecuteAsync(owner, $"REVOKE UPDATE ON projects.api_keys FROM \"{app}\"", Cancel);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret), Cancel)).StatusCode);
        Assert.Contains("An API key's last use could not be recorded", host.Logs.AllText, StringComparison.Ordinal);
    }
}

/// <summary>Where a key may go: surfaces, the project binding and scopes (spec 0013, AC-11 to AC-13).</summary>
public sealed class ApiKeyAccessTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_key_is_refused_by_management_endpoints_and_by_a_route_with_no_surface()
    {
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, secret) = await client.CreateKeyAsync(admin, project, Cancel, scopes: [.. ApiScopes.All.Where(s => s != ApiScopes.AuthForwardClientIp)]);

        foreach (var (method, path) in new[] { (HttpMethod.Get, "/v1/api_keys"), (HttpMethod.Post, "/v1/api_keys"), (HttpMethod.Get, "/v1/projects"), (HttpMethod.Get, "/v1/account/session"), (HttpMethod.Get, "/v1/test/keys/untagged") })
        {
            var problem = await ApiTestHost.ProblemAsync(
                await client.SendAsync(ContractCheck.Skip(WithKey(method, path, secret, json: method == HttpMethod.Post ? new { name = "K", scopes = new[] { "auth.read" } } : null)), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
            Assert.Contains("client and server", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_session_is_refused_by_server_endpoints()
    {
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/test/keys/any", admin, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
    }

    [Fact]
    public async Task A_key_actor_without_a_scope_list_is_refused_everywhere()
    {
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = Orvano.Wire.Ids.ProjectId.Parse(await client.CreateProjectIdAsync(admin, "Store", Cancel), null);
        var actor = new Orvano.Wire.Actor(Orvano.Wire.ActorType.ApiKey, Guid.CreateVersion7(), "test");
        await ApiTestHost.ProblemAsync(await client.SendAsync(ApiTestHost.Request(HttpMethod.Get, "/v1/test/keys/any", actor: actor, project: project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
    }

    [Fact]
    public async Task The_project_header_is_optional_for_a_key_and_must_name_its_own_project()
    {
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        var (_, secret) = await client.CreateKeyAsync(admin, project, Cancel);

        var none = await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/read", secret), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(project, none.GetProperty("project_id").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/read", secret, project), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/read", secret, other), Cancel), HttpStatusCode.Forbidden, "project.mismatch");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/read", secret, "prj_nope"), Cancel), HttpStatusCode.BadRequest, "id.invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret, other), Cancel), HttpStatusCode.Forbidden, "project.mismatch");
    }

    [Fact]
    public async Task A_key_needs_the_endpoints_exact_scope_and_write_does_not_include_read()
    {
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, writer) = await client.CreateKeyAsync(admin, project, Cancel, scopes: ["database.write"]);
        var (_, reader) = await client.CreateKeyAsync(admin, project, Cancel, scopes: ["database.read", "storage.read"]);

        var refused = await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/read", writer), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");
        Assert.Contains("database.read", refused.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Post, "/v1/test/keys/write", writer, json: new { }), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/read", reader), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Post, "/v1/test/keys/write", reader, json: new { }), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/client", reader), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/unscoped", reader), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
    }

    [Fact]
    public async Task The_project_wall_hides_another_projects_keys_and_the_lookup_is_closed_to_public()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var a = await client.CreateProjectIdAsync(admin, "A", Cancel);
        var b = await client.CreateProjectIdAsync(admin, "B", Cancel);
        await client.CreateKeyAsync(admin, b, Cancel);
        var projectA = Orvano.Wire.Ids.ProjectId.Parse(a, null).Value;
        var logins = host.Services.GetRequiredService<Orvano.Infrastructure.Database.DatabaseLogins>();
        var app = logins.AppUser;

        await using var connection = new Npgsql.NpgsqlConnection(new Npgsql.NpgsqlConnectionStringBuilder(owner) { Username = app, Password = logins.AppPassword }.ConnectionString);
        await connection.OpenAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        await using (var setup = new Npgsql.NpgsqlCommand($"SELECT set_config('orvano.project_id', '{projectA}', true)", connection, transaction))
        {
            await setup.ExecuteNonQueryAsync(Cancel);
        }

        foreach (var sql in new[] { "SELECT count(*) FROM projects.api_keys", "WITH x AS (UPDATE projects.api_keys SET name = 'x' RETURNING 1) SELECT count(*) FROM x", "WITH x AS (DELETE FROM projects.api_keys RETURNING 1) SELECT count(*) FROM x" })
        {
            await using var command = new Npgsql.NpgsqlCommand(sql, connection, transaction);
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync(Cancel))!);
        }

        await transaction.RollbackAsync(Cancel);
        Assert.False(await ScalarAsync<bool>(owner, "SELECT has_function_privilege('public', 'projects.find_api_key(bytea)', 'EXECUTE')", Cancel));
        Assert.True(await ScalarAsync<bool>(owner, $"SELECT has_function_privilege('{app}', 'projects.find_api_key(bytea)', 'EXECUTE')", Cancel));
    }
}

/// <summary>The scope list and the one mark rule (spec 0013, AC-13, AC-20).</summary>
public sealed class ScopeCoverageTests
{
    [Fact]
    public void The_scope_list_is_the_eighteen_names_in_order()
    {
        Assert.Equal(
            ["auth.read", "auth.write", "auth.forward_client_ip", "database.read", "database.write", "email.read", "email.write", "functions.read", "functions.write",
                "logs.read", "realtime.read", "realtime.write", "sites.read", "sites.write", "storage.read", "storage.write", "webhooks.read", "webhooks.write"],
            ApiScopes.All);
        Assert.All(ApiScopes.All.Where(s => s != ApiScopes.AuthForwardClientIp), s => Assert.Matches(new Regex("^[a-z]+\\.(read|write)$"), s));
    }

    [Fact]
    public async Task Every_client_and_server_endpoint_of_the_real_host_carries_exactly_one_scope_mark()
    {
        await using var host = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase);
        Assert.Empty(ScopeCoverage.Check(host.Services.GetRequiredService<IEnumerable<EndpointDataSource>>()));
    }

    [Fact]
    public async Task No_mark_two_marks_a_read_scope_on_a_change_and_a_mark_on_an_anonymous_endpoint_are_each_reported()
    {
        await using var bad = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase, configureServices: s => s.AddV1Endpoints(v1 =>
        {
            var group = v1.MapGroup("/planted");
            group.MapGet("/none", () => "x").WithSurface(ApiSurface.Server);
            group.MapGet("/two", () => "x").WithSurface(ApiSurface.Server).RequiresScope(ApiScopes.AuthRead).RequiresNoScope();
            group.MapPost("/write", () => "x").WithSurface(ApiSurface.Client).RequiresScope(ApiScopes.StorageRead);
            group.MapGet("/open", () => "x").WithSurface(ApiSurface.Client).RequiresNoScope().AllowAnonymous();
            group.MapPost("/fine", () => "x").WithSurface(ApiSurface.Server).RequiresScope(ApiScopes.StorageWrite);
        }));

        var violations = ScopeCoverage.Check(bad.Services.GetRequiredService<IEnumerable<EndpointDataSource>>());

        Assert.Equal(4, violations.Count);
        Assert.Contains(violations, v => v.StartsWith("GET /v1/planted/none carries no scope mark", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("GET /v1/planted/two carries 2 scope marks", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("POST /v1/planted/write makes a change and carries the read scope storage.read", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("GET /v1/planted/open is anonymous and carries a scope mark", StringComparison.Ordinal));
    }

    [Fact]
    public void A_scope_that_is_not_on_the_list_stops_the_mapping()
    {
        var app = WebApplication.CreateSlimBuilder().Build();
        Assert.Throws<ArgumentException>(() => app.MapGet("/v1/x", () => "x").RequiresScope("nope.read"));
    }

    [Fact]
    public void The_committed_contract_names_the_scope_of_every_key_operation_and_the_scope_list_as_the_create_enum()
    {
        var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(ContractCases.RepoRoot, "contract", "openapi.json")))!;
        var current = document["paths"]!["/v1/api_key"]!["get"]!;
        Assert.Equal("none", current["x-orvano-scope"]!.GetValue<string>());
        Assert.Equal("""[{"bearer":[]}]""", current["security"]!.ToJsonString());
        Assert.Equal("#/components/parameters/ProjectOptional", current["parameters"]![0]!["$ref"]!.GetValue<string>());
        Assert.Equal(ApiScopes.All, document["components"]!["schemas"]!["CreateApiKeyRequest"]!["properties"]!["scopes"]!["items"]!["enum"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.Null(document["components"]!["schemas"]!["ApiKeyBody"]!["properties"]!["scopes"]!["items"]!["enum"]);
        Assert.Null(document["paths"]!["/v1/api_keys"]!["get"]!["x-orvano-scope"]);
    }
}

/// <summary>A secret is shown once and is found nowhere else (spec 0013, AC-2).</summary>
public sealed class ApiKeyLeakTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_secret_or_hash_reaches_a_log_an_event_an_audit_row_the_idempotency_store_or_another_response()
    {
        var (host, owner, admin) = await StartWithProbesAsync(postgres, Cancel, new Dictionary<string, string> { ["Logging:LogLevel:Default"] = "Debug", ["Logging:LogLevel:Npgsql"] = "Debug" });
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var otherBodies = new StringBuilder();

        async Task<string> SendAsync(HttpRequestMessage request, bool holdsSecret = false)
        {
            using (request)
            {
                request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                using var response = await client.SendAsync(ContractCheck.Skip(request), Cancel);
                var text = await response.Content.ReadAsStringAsync(Cancel);
                if (!holdsSecret)
                {
                    otherBodies.AppendLine(text);
                }

                return text;
            }
        }

        var created = JsonDocument.Parse(await SendAsync(InProject(HttpMethod.Post, "/v1/api_keys", admin, project, new { name = "K", scopes = new[] { "database.read" } }), holdsSecret: true)).RootElement;
        var first = created.GetProperty("secret").GetString()!;
        var id = created.GetProperty("id").GetString()!;
        var rolled = JsonDocument.Parse(await SendAsync(InProject(HttpMethod.Post, $"/v1/api_keys/{id}/roll", admin, project, new { grace_period_seconds = 3600 }), holdsSecret: true)).RootElement;
        var second = rolled.GetProperty("secret").GetString()!;

        await SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/read", first));
        await SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/client", second));
        await SendAsync(WithKey(HttpMethod.Get, "/v1/api_keys", second));
        await SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", second[..^1] + (second[^1] == '0' ? '1' : '0')));
        await SendAsync(InProject(HttpMethod.Get, "/v1/api_keys?status=all", admin, project));
        await SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{rolled.GetProperty("id").GetString()}", admin, project));
        await SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", second));
        await host.Relay().RelayOnceAsync(Cancel);

        var rows = string.Join("\n", await ColumnAsync(superuser, """
            SELECT coalesce(payload::text, '') FROM core.outbox_events
            UNION ALL SELECT coalesce(payload::text, '') FROM core.events
            UNION ALL SELECT concat_ws(' ', actor_name, target_id, diff::text) FROM core.audit_events
            UNION ALL SELECT concat_ws(' ', key, response_headers::text, convert_from(coalesce(response_body, ''::bytea), 'UTF8')) FROM core.idempotency_keys
            """, Cancel));
        Assert.NotEmpty(rows);
        foreach (var secret in new[] { first, second })
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
            foreach (var text in new[] { secret, Convert.ToHexStringLower(hash), Convert.ToHexString(hash), Convert.ToBase64String(hash) })
            {
                Assert.DoesNotContain(text, host.Logs.AllText, StringComparison.Ordinal);
                Assert.DoesNotContain(text, rows, StringComparison.Ordinal);
                Assert.DoesNotContain(text, otherBodies.ToString(), StringComparison.Ordinal);
            }
        }
    }
}

/// <summary>
/// Where each value of a key comes from (spec 0013, verify.md "Value sourcing"): the ID and secret, the stored hint,
/// the copied name and scopes, the default grace, one time per change, the actor, paging, the expiry boundary and the
/// rate limit partition.
/// </summary>
public sealed class ApiKeyValueSourcingTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // Whole seconds, so a time stored in Postgres (microseconds) reads back exactly.
    private static ManualClock WholeSecondClock() => new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

    [Fact]
    public async Task Two_creates_get_their_own_ids_and_secrets_and_the_row_keeps_the_last_four_characters()
    {
        // covers: AC-1
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var (one, oneSecret) = await client.CreateKeyAsync(admin, project, Cancel, name: "One");
        var (two, twoSecret) = await client.CreateKeyAsync(admin, project, Cancel, name: "Two");

        var ids = new[] { one.GetProperty("id").GetString()!, two.GetProperty("id").GetString()! };
        Assert.All(ids, id => Assert.StartsWith("key_", id, StringComparison.Ordinal));
        Assert.NotEqual(ids[0], ids[1]);
        Assert.NotEqual(oneSecret, twoSecret);
        Assert.Equal([oneSecret[^4..], twoSecret[^4..]], await ColumnAsync(owner, "SELECT secret_hint FROM projects.api_keys ORDER BY name", Cancel));
    }

    [Fact]
    public async Task A_roll_copies_the_name_the_old_key_has_now_not_the_one_it_was_created_with()
    {
        // covers: AC-7
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (key, _) = await client.CreateKeyAsync(admin, project, Cancel, name: "First", scopes: ["storage.write", "auth.read"]);
        var path = $"/v1/api_keys/{key.GetProperty("id").GetString()}";
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(InProject(HttpMethod.Patch, path, admin, project, new { name = "Renamed" }), Cancel)).StatusCode);

        var successor = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"{path}/roll", admin, project, new { }), Cancel), HttpStatusCode.Created, Cancel);

        Assert.Equal("Renamed", successor.GetProperty("name").GetString());
        Assert.Equal(["auth.read", "storage.write"], successor.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()));
    }

    [Fact]
    public async Task A_roll_with_no_grace_in_the_body_uses_the_default_grace_setting()
    {
        // covers: AC-7
        var clock = WholeSecondClock();
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel, new Dictionary<string, string> { ["Projects:ApiKeys:DefaultRollGrace"] = "01:00:00" }, clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (key, secret) = await client.CreateKeyAsync(admin, project, Cancel);
        var path = $"/v1/api_keys/{key.GetProperty("id").GetString()}";

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"{path}/roll", admin, project, new { }), Cancel), HttpStatusCode.Created, Cancel);

        var old = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, path, admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(clock.GetUtcNow().AddHours(1), old.GetProperty("expires_at").GetDateTimeOffset());
        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret), Cancel)).StatusCode);
    }

    [Fact]
    public async Task Every_row_event_and_audit_row_of_one_change_carries_the_same_time_and_the_sessions_account()
    {
        // covers: AC-1, AC-7
        var clock = WholeSecondClock();
        var (host, owner, admin) = await StartWithProbesAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        clock.Advance(TimeSpan.FromMinutes(1));
        var created = clock.GetUtcNow();
        var (key, _) = await client.CreateKeyAsync(admin, project, Cancel);
        var oldId = Orvano.Wire.Ids.ApiKeyId.Parse(key.GetProperty("id").GetString()!, null).Value;

        Assert.Equal([created], await TimesAsync(owner, """
            SELECT created_at FROM projects.api_keys
            UNION ALL SELECT updated_at FROM projects.api_keys
            UNION ALL SELECT occurred_at FROM core.outbox_events WHERE type LIKE 'api_key.%'
            UNION ALL SELECT occurred_at FROM core.audit_events WHERE action LIKE 'api_key.%'
            """));
        Assert.Equal([$"account:{admin.AccountId}"], await ColumnAsync(owner, """
            SELECT DISTINCT actor_type || ':' || core.typeid('acc', actor_id) FROM (
                SELECT actor_type, actor_id FROM core.outbox_events WHERE type = 'api_key.created'
                UNION ALL SELECT actor_type, actor_id FROM core.audit_events WHERE action = 'api_key.created') a
            """, Cancel));

        clock.Advance(TimeSpan.FromMinutes(1));
        var rolled = clock.GetUtcNow();
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/api_keys/{key.GetProperty("id").GetString()}/roll", admin, project, new { grace_period_seconds = 600 }), Cancel), HttpStatusCode.Created, Cancel);

        Assert.Equal([rolled], await TimesAsync(owner, $"""
            SELECT created_at FROM projects.api_keys WHERE id <> '{oldId}'
            UNION ALL SELECT updated_at FROM projects.api_keys
            UNION ALL SELECT occurred_at FROM core.outbox_events WHERE type LIKE 'api_key.%' AND occurred_at > $1
            UNION ALL SELECT occurred_at FROM core.audit_events WHERE action LIKE 'api_key.%' AND occurred_at > $1
            """, created));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE occurred_at = $1", Cancel, rolled));
    }

    [Fact]
    public async Task A_key_expiring_exactly_now_is_refused_and_the_detail_names_its_expiry()
    {
        // covers: AC-9
        var clock = WholeSecondClock();
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var expiresAt = clock.GetUtcNow().AddHours(1);
        var (_, secret) = await client.CreateKeyAsync(admin, project, Cancel, expiresAt: expiresAt);

        clock.Advance(TimeSpan.FromHours(1) - TimeSpan.FromMilliseconds(1));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret), Cancel)).StatusCode);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        var refused = await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", secret), Cancel), HttpStatusCode.Unauthorized, "api_key.expired");
        Assert.Contains(expiresAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture), refused.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_key_reads_itself_and_not_another_key_of_its_project()
    {
        // covers: AC-14
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (one, oneSecret) = await client.CreateKeyAsync(admin, project, Cancel, name: "One");
        var (two, twoSecret) = await client.CreateKeyAsync(admin, project, Cancel, name: "Two");

        var readOne = await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", oneSecret), Cancel), HttpStatusCode.OK, Cancel);
        var readTwo = await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", twoSecret), Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal(one.GetProperty("id").GetString(), readOne.GetProperty("id").GetString());
        Assert.Equal(two.GetProperty("id").GetString(), readTwo.GetProperty("id").GetString());
    }

    [Fact]
    public async Task Paging_through_more_than_a_page_of_keys_gives_each_once_newest_first_and_a_cursor_keeps_its_filter()
    {
        // covers: AC-4
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var created = new List<string>();
        for (var i = 0; i < 53; i++)
        {
            var (key, _) = await client.CreateKeyAsync(admin, project, Cancel, name: $"Key {i}");
            created.Add(key.GetProperty("id").GetString()!);
        }

        var first = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/api_keys", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var cursor = first.GetProperty("next_cursor").GetString()!;
        var second = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/api_keys?cursor={Uri.EscapeDataString(cursor)}", admin, project), Cancel), HttpStatusCode.OK, Cancel);

        var firstIds = first.GetProperty("data").EnumerateArray().Select(k => k.GetProperty("id").GetString()!).ToList();
        var secondIds = second.GetProperty("data").EnumerateArray().Select(k => k.GetProperty("id").GetString()!).ToList();
        Assert.Equal(50, firstIds.Count);
        Assert.Equal(3, secondIds.Count);
        Assert.Equal(JsonValueKind.Null, second.GetProperty("next_cursor").ValueKind);
        var all = firstIds.Concat(secondIds).ToList();
        Assert.Equal(created.Order(StringComparer.Ordinal), all.Order(StringComparer.Ordinal));
        Assert.Equal(all.OrderByDescending(id => id, StringComparer.Ordinal), all);

        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/api_keys?status=all&cursor={Uri.EscapeDataString(cursor)}", admin, project), Cancel), HttpStatusCode.BadRequest, "pagination.cursor_invalid");
    }

    [Fact]
    public async Task Each_key_is_rate_limited_on_its_own_in_the_server_tier_not_by_its_address()
    {
        // covers: AC-8
        var clock = WholeSecondClock();
        var (host, _, admin) = await StartWithProbesAsync(postgres, Cancel, new Dictionary<string, string> { ["Api:RateLimits:Server"] = "3" }, clock);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, spent) = await client.CreateKeyAsync(admin, project, Cancel, name: "Spent");
        var (_, fresh) = await client.CreateKeyAsync(admin, project, Cancel, name: "Fresh");
        const string Peer = "203.0.113.80";

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/read", spent, peer: Peer), Cancel)).StatusCode);
        }

        using var limited = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/read", spent, peer: Peer), Cancel);
        await ApiTestHost.ProblemAsync(limited, HttpStatusCode.TooManyRequests, "rate_limit.exceeded");
        Assert.Equal("3", limited.Headers.GetValues("RateLimit-Limit").Single());

        using var other = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/test/keys/read", fresh, peer: Peer), Cancel);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal("2", other.Headers.GetValues("RateLimit-Remaining").Single());
    }

    private static async Task<List<DateTimeOffset>> TimesAsync(string owner, string sql, params object[] parameters)
    {
        var times = new List<DateTimeOffset>();
        await using var connection = new Npgsql.NpgsqlConnection(owner);
        await connection.OpenAsync(Cancel);
        await using var command = new Npgsql.NpgsqlCommand($"SELECT DISTINCT t FROM ({sql}) AS times(t)", connection);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = parameter });
        }

        await using var reader = await command.ExecuteReaderAsync(Cancel);
        while (await reader.ReadAsync(Cancel))
        {
            times.Add(reader.GetFieldValue<DateTimeOffset>(0));
        }

        return times;
    }
}
