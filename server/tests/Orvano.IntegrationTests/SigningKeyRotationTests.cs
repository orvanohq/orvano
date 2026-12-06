using System.Net;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Auth.UserSessions;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The JWKS, key rotation with an overlap, revoke, the limit, the trim, and the first key made on demand (spec 0016, AC-13 to AC-16).</summary>
public sealed class SigningKeyRotationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_project_with_no_key_gets_exactly_one_from_two_starts_at_once_and_a_dry_run_makes_none()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.CreateUserIdAsync(key, project, Cancel);
        Assert.Equal(0L, await KeyCountAsync(owner, project));

        var dry = WithKey(HttpMethod.Post, $"/v1/users/{user}/sessions", key, project, new { });
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var dryBody = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(dryBody.GetProperty("dry_run").GetBoolean());
        Assert.DoesNotContain("orr_", dryBody.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0L, await KeyCountAsync(owner, project));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.data_keys WHERE core.typeid('prj', project_id) = $1", Cancel, project));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));

        await Task.WhenAll(client.StartSessionAsync(key, project, user, Cancel), client.StartSessionAsync(key, project, user, Cancel));

        Assert.Equal(1L, await KeyCountAsync(owner, project));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'signing_key.created'", Cancel));
        Assert.Equal(["api_key"], await ColumnAsync(owner, "SELECT actor_type FROM core.audit_events WHERE action = 'signing_key.created'", Cancel));
    }

    [Fact]
    public async Task The_jwks_lists_current_then_retiring_keys_with_public_parts_only_and_a_cache_header()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        await client.SignedInUserAsync(key, project, Cancel);
        var old = await CurrentKidAsync(client, admin, project);
        var rotated = await RotateAsync(client, admin, project);

        var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/v1/auth/projects/{project}/jwks"), Cancel);
        Assert.Equal("public, max-age=300", response.Headers.CacheControl?.ToString());
        var jwks = await JsonAsync(response, HttpStatusCode.OK, Cancel);
        var keys = jwks.GetProperty("keys").EnumerateArray().ToList();
        Assert.Equal([rotated, old], keys.Select(k => k.GetProperty("kid").GetString()));
        foreach (var jwk in keys)
        {
            Assert.Equal(["alg", "crv", "kid", "kty", "use", "x", "y"], jwk.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            Assert.Equal("ES256", jwk.GetProperty("alg").GetString());
            Assert.Equal("sig", jwk.GetProperty("use").GetString());
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/v1/auth/projects/{Wire.Ids.ProjectId.New()}/jwks"), Cancel), HttpStatusCode.NotFound, "project.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/v1/auth/projects/nope/jwks"), Cancel), HttpStatusCode.BadRequest, "id.invalid");
    }

    [Fact]
    public async Task After_a_rotation_both_keys_verify_until_the_old_one_retires_and_the_trim_then_deletes_it()
    {
        var clock = new ManualClock(DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())); // whole milliseconds: Postgres keeps microseconds
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var before = await client.SignedInUserAsync(key, project, Cancel);
        var old = await CurrentKidAsync(client, admin, project);

        var rotate = await client.SendAsync(InProject(HttpMethod.Post, "/v1/signing_keys", admin, project, new { }), Cancel);
        var created = await JsonAsync(rotate, HttpStatusCode.Created, Cancel);
        var rotated = created.GetProperty("id").GetString()!;
        Assert.Equal($"/v1/signing_keys/{rotated}", rotate.Headers.Location?.OriginalString);
        Assert.Equal("current", created.GetProperty("status").GetString());
        var retiring = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/signing_keys/{old}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("retiring", retiring.GetProperty("status").GetString());
        Assert.Equal(clock.GetUtcNow().AddMinutes(20), retiring.GetProperty("retires_at").GetDateTimeOffset());
        Assert.Equal([old], await ColumnAsync(owner, "SELECT payload->>'signing_key_id' FROM core.outbox_events WHERE type = 'signing_key.superseded'", Cancel));

        var after = await client.SignedInUserAsync(key, project, Cancel);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", before.AccessToken, project), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", after.AccessToken, project), Cancel)).StatusCode);

        // The old key's tokens expire at 15 minutes; a token it signed is refused once it retires at 20, even if forged to live longer.
        clock.Advance(TimeSpan.FromMinutes(20));
        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/signing_keys", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal([rotated], list.GetProperty("data").EnumerateArray().Select(k => k.GetProperty("id").GetString()));
        var jwks = await JsonAsync(await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/v1/auth/projects/{project}/jwks"), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal([rotated], jwks.GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("kid").GetString()));
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/signing_keys/{old}", admin, project), Cancel), HttpStatusCode.NotFound, "signing_key.not_found");

        await host.EnqueueJobAsync(UserSessionJobs.TrimSigningKeys, NoPayload.Value, Cancel);
        for (var i = 0; i < 3; i++)
        {
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        Assert.Equal(1L, await KeyCountAsync(owner, project));
        Assert.Equal([old], await ColumnAsync(owner, "SELECT payload->>'signing_key_id' FROM core.outbox_events WHERE type = 'signing_key.deleted'", Cancel));
    }

    [Fact]
    public async Task Revoke_previous_kills_old_access_tokens_at_once_while_their_refresh_tokens_keep_working()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var old = await CurrentKidAsync(client, admin, project);

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/signing_keys", admin, project, new { revoke_previous = true }), Cancel), HttpStatusCode.Created, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", user.AccessToken, project), Cancel), HttpStatusCode.Unauthorized, "auth.token_invalid");
        var refreshed = await JsonAsync(await client.SendAsync(Refresh(project, user.RefreshToken), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", refreshed.GetProperty("access_token").GetString(), project), Cancel)).StatusCode);
        Assert.Equal([old], await ColumnAsync(owner, "SELECT payload->>'signing_key_id' FROM core.outbox_events WHERE type = 'signing_key.revoked'", Cancel));
        Assert.Equal(1L, await KeyCountAsync(owner, project));
    }

    [Fact]
    public async Task A_retiring_key_can_be_revoked_the_current_one_cannot_and_an_unknown_one_is_not_found()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        await client.SignedInUserAsync(key, project, Cancel);
        var old = await CurrentKidAsync(client, admin, project);
        var rotated = await RotateAsync(client, admin, project);

        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/signing_keys/{rotated}", admin, project), Cancel), HttpStatusCode.Conflict, "signing_key.current");
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/signing_keys/{old}", admin, project), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/signing_keys/{old}", admin, project), Cancel), HttpStatusCode.NotFound, "signing_key.not_found");
        Assert.Equal([old], await ColumnAsync(owner, "SELECT payload->>'signing_key_id' FROM core.outbox_events WHERE type = 'signing_key.revoked'", Cancel));
        Assert.Equal(1L, await KeyCountAsync(owner, project));
    }

    [Fact]
    public async Task Five_live_keys_hit_the_limit_revoke_previous_never_does_and_two_rotations_at_once_supersede_each_key_once()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        await client.SignedInUserAsync(key, project, Cancel);

        await Task.WhenAll(RotateAsync(client, admin, project), RotateAsync(client, admin, project));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.signing_keys WHERE retires_at IS NULL", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM (SELECT payload->>'signing_key_id' FROM core.outbox_events WHERE type = 'signing_key.superseded' GROUP BY 1 HAVING count(*) > 1) d", Cancel));

        await RotateAsync(client, admin, project);
        await RotateAsync(client, admin, project);
        Assert.Equal(5L, await KeyCountAsync(owner, project));
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/signing_keys", admin, project, new { }), Cancel), HttpStatusCode.Conflict, "signing_key.limit_reached");

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/signing_keys", admin, project, new { revoke_previous = true }), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Equal(1L, await KeyCountAsync(owner, project));
        // The previous current key and the four retiring ones: every key but the new one.
        Assert.Equal(5L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'signing_key.revoked'", Cancel));
    }

    [Fact]
    public async Task A_viewer_reads_keys_newest_first_but_rotates_and_revokes_nothing()
    {
        var (host, _, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        await client.SignedInUserAsync(key, project, Cancel);
        var old = await CurrentKidAsync(client, admin, project);
        var rotated = await RotateAsync(client, admin, project);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);

        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/signing_keys", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal([(rotated, "current"), (old, "retiring")], list.GetProperty("data").EnumerateArray().Select(k => (k.GetProperty("id").GetString(), k.GetProperty("status").GetString())));
        Assert.DoesNotContain("\"d\"", list.GetRawText(), StringComparison.Ordinal);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/signing_keys", viewer, project, new { }), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/signing_keys/{old}", viewer, project), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
    }

    private static async Task<string> RotateAsync(HttpClient client, TestSession admin, string project) =>
        (await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/signing_keys", admin, project, new { }), Cancel), HttpStatusCode.Created, Cancel)).GetProperty("id").GetString()!;

    private static async Task<string> CurrentKidAsync(HttpClient client, TestSession admin, string project)
    {
        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/signing_keys", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        return list.GetProperty("data").EnumerateArray().Single(k => k.GetProperty("status").GetString() == "current").GetProperty("id").GetString()!;
    }

    private static Task<long> KeyCountAsync(string owner, string project) =>
        ScalarAsync<long>(owner, "SELECT count(*) FROM auth.signing_keys WHERE core.typeid('prj', project_id) = $1", Cancel, project);
}
