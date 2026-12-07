using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Secrets;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.OAuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Saving, reading and removing a project's Google and Apple settings (spec 0022, AC-1, AC-2, AC-14; spec 0025, AC-4).</summary>
public sealed class OAuthProviderTests(PostgresFixture postgres, OidcStubFixture oidc) : IClassFixture<PostgresFixture>, IClassFixture<OidcStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_unconfigured_project_lists_both_providers_off_with_their_callback_urls()
    {
        var stub = oidc.Reset();
        var (host, _, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var page = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/oauth_providers", admin, project), Cancel), HttpStatusCode.OK, Cancel);

        var data = page.GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(["google", "apple"], data.Select(p => p.GetProperty("provider").GetString()));
        Assert.All(data, p =>
        {
            Assert.False(p.GetProperty("configured").GetBoolean());
            Assert.False(p.GetProperty("enabled").GetBoolean());
            Assert.False(p.GetProperty("has_secret").GetBoolean());
            Assert.Equal(JsonValueKind.Null, p.GetProperty("client_id").ValueKind);
            Assert.Equal($"http://localhost/auth/oauth/{p.GetProperty("provider").GetString()}/callback", p.GetProperty("callback_url").GetString());
        });
    }

    [Fact]
    public async Task A_google_save_seals_the_secret_writes_an_event_and_an_audit_row_without_it_and_later_saves_change_only_what_is_sent()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel, new Dictionary<string, string> { ["Auth:OAuth:CallbackBaseUrl"] = "https://api.example.com" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var saved = await JsonAsync(await client.SendAsync(SaveGoogle(stub, admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(saved.GetProperty("configured").GetBoolean());
        Assert.True(saved.GetProperty("enabled").GetBoolean());
        Assert.True(saved.GetProperty("has_secret").GetBoolean());
        Assert.Equal(stub.GoogleClientId, saved.GetProperty("client_id").GetString());
        Assert.Equal("https://api.example.com/auth/oauth/google/callback", saved.GetProperty("callback_url").GetString());
        Assert.DoesNotContain(stub.GoogleClientSecret, saved.GetRawText(), StringComparison.Ordinal);

        // The stored secret opens only with its scope, purpose and context.
        var sealedSecret = await ScalarAsync<byte[]>(owner, "SELECT secret FROM auth.oauth_providers", Cancel);
        Assert.DoesNotContain(stub.GoogleClientSecret, System.Text.Encoding.UTF8.GetString(sealedSecret!), StringComparison.Ordinal);
        await using var scope = host.Services.CreateAsyncScope();
        var opened = await scope.ServiceProvider.GetRequiredService<ISecretProtector>().UnprotectAsync(
            SecretScope.ForProject(Wire.Ids.ProjectId.Parse(project, null)), "auth.oauth.google_client_secret", sealedSecret!, "google", Cancel);
        Assert.Equal(stub.GoogleClientSecret, opened.Reveal());

        // A later save sends one field.
        var off = await JsonAsync(await client.SendAsync(SaveGoogle(stub, admin, project, new { enabled = false }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(off.GetProperty("enabled").GetBoolean());
        Assert.Equal(stub.GoogleClientId, off.GetProperty("client_id").GetString());
        Assert.Equal(sealedSecret, await ScalarAsync<byte[]>(owner, "SELECT secret FROM auth.oauth_providers", Cancel));

        // The same value again changes nothing and writes nothing.
        await JsonAsync(await client.SendAsync(SaveGoogle(stub, admin, project, new { enabled = false }), Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal(["google|true|client_id,client_secret,enabled", "google|false|enabled"], (await ColumnAsync(owner,
            "SELECT (payload->>'provider') || '|' || (payload->>'enabled') || '|' || (SELECT string_agg(c, ',' ORDER BY c) FROM jsonb_array_elements_text(payload->'changed') c) FROM core.outbox_events WHERE type = 'oauth_provider.updated' ORDER BY id", Cancel)));
        var audits = await ColumnAsync(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'oauth_provider.updated' ORDER BY occurred_at", Cancel);
        Assert.Equal(2, audits.Count);
        Assert.Contains("\"secret_changed\": true", audits[0], StringComparison.Ordinal);
        Assert.Contains("\"secret_changed\": false", audits[1], StringComparison.Ordinal);
        Assert.All(audits, a => Assert.DoesNotContain(stub.GoogleClientSecret, a, StringComparison.Ordinal));
        Assert.Equal(0L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM core.outbox_events WHERE payload::text LIKE '%{stub.GoogleClientSecret}%'", Cancel));
    }

    [Fact]
    public async Task An_apple_save_checks_the_key_and_ids_and_never_returns_the_key()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var saved = await JsonAsync(await client.SendAsync(SaveApple(stub, admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(stub.AppleTeamId, saved.GetProperty("apple_team_id").GetString());
        Assert.Equal(stub.AppleKeyId, saved.GetProperty("apple_key_id").GetString());
        Assert.True(saved.GetProperty("has_secret").GetBoolean());
        Assert.DoesNotContain("PRIVATE KEY", saved.GetRawText(), StringComparison.Ordinal);

        // A P-384 key, an RSA key and plain text are all refused.
        using var p384 = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP384);
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        foreach (var key in new[] { p384.ExportPkcs8PrivateKeyPem(), rsa.ExportPkcs8PrivateKeyPem(), "not a key" })
        {
            var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(SaveApple(stub, admin, project, new { apple_private_key = key }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Equal("apple_private_key", Assert.Single(problem.GetProperty("errors").EnumerateArray()).GetProperty("field").GetString());
        }

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'oauth_provider.updated'", Cancel));
    }

    [Theory]
    [InlineData("google", "{}", "body")]
    [InlineData("google", "{\"client_id\":\"x.apps.example.com\"}", "client_secret")]
    [InlineData("google", "{\"client_secret\":\"s\"}", "client_id")]
    [InlineData("google", "{\"client_id\":\"has space\",\"client_secret\":\"s\"}", "client_id")]
    [InlineData("google", "{\"client_id\":\"x\",\"client_secret\":\"s\",\"apple_team_id\":\"ABCDEFGHIJ\"}", "apple_team_id")]
    [InlineData("apple", "{\"client_id\":\"com.example\",\"client_secret\":\"s\"}", "client_secret")]
    [InlineData("apple", "{\"client_id\":\"com.example\",\"apple_team_id\":\"short\",\"apple_key_id\":\"ABCDEFGHIJ\",\"apple_private_key\":\"x\"}", "apple_team_id")]
    [InlineData("google", "{\"client_id\":\"x\",\"client_secret\":\"s\",\"enabled\":\"yes\"}", "enabled")]
    [InlineData("google", "{\"client_id\":5,\"client_secret\":\"s\"}", "client_id")]
    [InlineData("google", "{\"client_id\":\"x\",\"client_secret\":5}", "client_secret")]
    public async Task A_bad_first_save_is_refused_by_field(string provider, string json, string field)
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        using var request = InProject(HttpMethod.Patch, $"/v1/oauth_providers/{provider}", admin, project);
        request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.BadRequest, "request.validation_failed");

        Assert.Contains(problem.GetProperty("errors").EnumerateArray(), e => e.GetProperty("field").GetString() == field);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_providers", Cancel));
    }

    [Fact]
    public async Task An_unknown_provider_is_refused_on_every_operation()
    {
        var stub = oidc.Reset();
        var (host, _, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Patch, HttpMethod.Delete })
        {
            var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(method, "/v1/oauth_providers/github", admin, project, method == HttpMethod.Patch ? new { enabled = true } : null), Cancel),
                HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Equal("provider", Assert.Single(problem.GetProperty("errors").EnumerateArray()).GetProperty("field").GetString());
        }
    }

    [Fact]
    public async Task Delete_removes_the_settings_with_an_event_and_a_second_delete_changes_nothing()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, "/v1/oauth_providers/apple", admin, project), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, "/v1/oauth_providers/apple", admin, project), Cancel)).StatusCode);

        var apple = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/oauth_providers/apple", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(apple.GetProperty("configured").GetBoolean());
        Assert.Equal(["google"], await ColumnAsync(owner, "SELECT provider FROM auth.oauth_providers", Cancel));
        Assert.Equal(["apple"], await ColumnAsync(owner, "SELECT payload->>'provider' FROM core.outbox_events WHERE type = 'oauth_provider.deleted'", Cancel));
    }

    [Fact]
    public async Task A_viewer_reads_but_cannot_change_and_a_dry_run_saves_nothing()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/oauth_providers/google", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(SaveGoogle(stub, viewer, project), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, "/v1/oauth_providers/google", viewer, project), Cancel), HttpStatusCode.Forbidden, "auth.role_required");

        using var dry = SaveGoogle(stub, admin, project);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var body = await OAuthTestSupport.DryRunResultAsync(await client.SendAsync(dry, Cancel), 200, Cancel);
        Assert.True(body.GetProperty("configured").GetBoolean());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_providers", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type LIKE 'oauth_provider.%'", Cancel));
    }

    [Fact]
    public async Task Native_client_ids_are_checked_replaced_when_sent_kept_when_absent_and_audited()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var first = await JsonAsync(await client.SendAsync(SaveGoogle(stub, admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Empty(first.GetProperty("native_client_ids").EnumerateArray());

        foreach (var bad in new object?[]
        {
            Enumerable.Range(0, 11).Select(i => $"client-{i}").ToArray(),
            new[] { "same", "same" },
            new[] { "" },
            new[] { "has space" },
            new[] { new string('x', 256) },
            new[] { "caf\u00e9" },
            null,
        })
        {
            var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(SaveGoogle(stub, admin, project, new Dictionary<string, object?> { ["native_client_ids"] = bad }), Cancel),
                HttpStatusCode.BadRequest, "request.validation_failed");
            Assert.Contains(problem.GetProperty("errors").EnumerateArray(), e => e.GetProperty("field").GetString() == "native_client_ids");
        }

        var ids = new[] { "ios.apps.example.com", "IOS.apps.example.com" };
        var saved = await JsonAsync(await client.SendAsync(SaveGoogle(stub, admin, project, new { native_client_ids = ids }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(ids, saved.GetProperty("native_client_ids").EnumerateArray().Select(e => e.GetString()));

        var kept = await JsonAsync(await client.SendAsync(SaveGoogle(stub, admin, project, new { enabled = false }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(ids, kept.GetProperty("native_client_ids").EnumerateArray().Select(e => e.GetString()));
        var read = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/oauth_providers/google", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(ids, read.GetProperty("native_client_ids").EnumerateArray().Select(e => e.GetString()));

        // The same list again changes nothing; an empty list clears it.
        await JsonAsync(await client.SendAsync(SaveGoogle(stub, admin, project, new { native_client_ids = ids }), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.SendAsync(SaveGoogle(stub, admin, project, new { native_client_ids = Array.Empty<string>() }), Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal(["client_id,client_secret,enabled", "native_client_ids", "enabled", "native_client_ids"], await ColumnAsync(owner,
            "SELECT (SELECT string_agg(c, ',' ORDER BY c) FROM jsonb_array_elements_text(payload->'changed') c) FROM core.outbox_events WHERE type = 'oauth_provider.updated' ORDER BY id", Cancel));
        var audits = await ColumnAsync(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'oauth_provider.updated' ORDER BY occurred_at", Cancel);
        Assert.Contains("\"native_client_ids\": [\"ios.apps.example.com\", \"IOS.apps.example.com\"]", audits[1], StringComparison.Ordinal);
        Assert.DoesNotContain("native_client_ids", audits[2], StringComparison.Ordinal);
        Assert.Contains("\"native_client_ids\": []", audits[3], StringComparison.Ordinal);
    }
}
