using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.BreachTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Changing a project's security settings and the flows that read them (spec 0026, AC-2, AC-3, AC-5, AC-10, AC-18).</summary>
public sealed class SecuritySettingsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Path = "/v1/auth/security_settings";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_developer_change_writes_one_event_and_an_audit_row_naming_only_what_changed_and_the_next_request_uses_it()
    {
        var (host, owner, admin) = await StartAsync(new Dictionary<string, string> { ["Auth:Limits:Enabled"] = "true" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel);

        // Warm the cache with the defaults: the change must drop it.
        await ApiTestHost.ProblemAsync(await SignInAsync(client, project, "10.9.0.1"), HttpStatusCode.Unauthorized, "auth.invalid_credentials");

        var body = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, developer, project, new
        {
            limits = new { sign_in_per_ip = new { max = 2, window_seconds = 60 }, email_per_ip = new { max = 20, window_seconds = 3600 } },
            password_min_length = 12,
        }), Cancel), HttpStatusCode.OK, Cancel);

        var signIn = body.GetProperty("limits").GetProperty("sign_in_per_ip");
        Assert.Equal((2, 60, false), (signIn.GetProperty("max").GetInt32(), signIn.GetProperty("window_seconds").GetInt32(), signIn.GetProperty("is_default").GetBoolean()));
        Assert.False(body.GetProperty("limits").GetProperty("email_per_ip").GetProperty("is_default").GetBoolean());
        Assert.Equal(12, body.GetProperty("password_min_length").GetProperty("value").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, body.GetProperty("updated_at").ValueKind);

        // email_per_ip was set to its default value: an override, but no effective change, so neither event nor audit names it.
        var payload = JsonDocument.Parse((await ColumnAsync(owner, "SELECT payload::text FROM core.outbox_events WHERE type = 'security_settings.updated'", Cancel)).Single()).RootElement;
        Assert.Equal(["sign_in_per_ip", "password_min_length"], payload.GetProperty("changed").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(30, payload.GetProperty("before").GetProperty("sign_in_per_ip").GetProperty("max").GetInt32());
        Assert.Equal(12, payload.GetProperty("after").GetProperty("password_min_length").GetInt32());
        var diff = JsonDocument.Parse((await ColumnAsync(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'security_settings.updated'", Cancel)).Single()).RootElement;
        Assert.Equal(["sign_in_per_ip", "password_min_length"], diff.GetProperty("after").EnumerateObject().Select(p => p.Name));
        Assert.Equal(8, diff.GetProperty("before").GetProperty("password_min_length").GetInt32());

        // The next sign in uses the new limit at once: a new limit counts from zero, so two pass, then the address is refused.
        await ApiTestHost.ProblemAsync(await SignInAsync(client, project, "10.9.0.1"), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        await ApiTestHost.ProblemAsync(await SignInAsync(client, project, "10.9.0.1"), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        await ApiTestHost.ProblemAsync(await SignInAsync(client, project, "10.9.0.1"), HttpStatusCode.TooManyRequests, "auth.rate_limited");

        // The same values again, or an empty body, change nothing and write nothing.
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, developer, project, new { password_min_length = 12 }), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, developer, project, new { }), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, developer, project, new { limits = new { } }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));

        // null resets: limits: null resets all seven.
        var reset = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, developer, project, new { limits = (object?)null, password_min_length = (int?)null }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.All(reset.GetProperty("limits").EnumerateObject(), l => Assert.True(l.Value.GetProperty("is_default").GetBoolean()));
        Assert.True(reset.GetProperty("password_min_length").GetProperty("is_default").GetBoolean());
        Assert.Equal("{}", await ScalarAsync<string>(owner, "SELECT overrides::text FROM auth.security_settings", Cancel));
    }

    [Theory]
    [InlineData("""{"limits": {"sign_in_per_ip": {"max": 0, "window_seconds": 60}}}""", "limits.sign_in_per_ip.max", "out_of_range")]
    [InlineData("""{"limits": {"sign_in_per_ip": {"max": 10001, "window_seconds": 60}}}""", "limits.sign_in_per_ip.max", "out_of_range")]
    [InlineData("""{"limits": {"sign_in_per_ip": {"max": 5, "window_seconds": 120}}}""", "limits.sign_in_per_ip.window_seconds", "invalid_value")]
    [InlineData("""{"limits": {"sign_in_per_ip": {"max": 5}}}""", "limits.sign_in_per_ip.window_seconds", "required")]
    [InlineData("""{"sign_in_lock": {"max_failures": 101, "window_seconds": 900}}""", "sign_in_lock.max_failures", "out_of_range")]
    [InlineData("""{"sign_in_lock": {"window_seconds": 900}}""", "sign_in_lock.max_failures", "required")]
    [InlineData("""{"password_min_length": 7}""", "password_min_length", "out_of_range")]
    [InlineData("""{"password_min_length": 65}""", "password_min_length", "out_of_range")]
    public async Task An_invalid_update_is_refused_on_its_field_and_writes_nothing(string json, string field, string code)
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(Raw(admin, project, json), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");

        var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
        Assert.Equal((field, code), (error.GetProperty("field").GetString(), error.GetProperty("code").GetString()));
        Assert.Equal(0, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.security_settings", Cancel));
    }

    [Theory]
    [InlineData("""{"limits": {"sign_in_per_hour": {"max": 5, "window_seconds": 60}}}""", "request.unknown_field")]
    [InlineData("""{"limits": {"sign_in_per_ip": {"max": 5, "window_seconds": 60, "burst": 2}}}""", "request.unknown_field")]
    [InlineData("""{"breached_password_check": "no"}""", "request.validation_failed")]
    public async Task An_unknown_field_or_a_wrong_type_is_refused(string json, string code)
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        using var response = await client.SendAsync(Raw(admin, project, json), Cancel);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>(Cancel)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_viewer_a_key_and_a_user_cannot_change_the_settings_and_a_dry_run_writes_nothing()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        var user = UserOf(await client.SignUpAsync(project, "ada@example.com", Cancel));
        var change = new { password_min_length = 10 };

        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, viewer, project, change), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Patch, Path, key, project, change), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, Path, key, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Patch, Path, user.AccessToken, project, change), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");

        var dry = InProject(HttpMethod.Patch, Path, admin, project, change);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var answered = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(10, answered.GetProperty("result").GetProperty("password_min_length").GetProperty("value").GetInt32());
        Assert.Equal(0, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.security_settings", Cancel));
        Assert.Equal(0, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'security_settings.updated'", Cancel));
        var read = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, Path, admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(8, read.GetProperty("password_min_length").GetProperty("value").GetInt32());
    }

    [Fact]
    public async Task The_project_minimum_binds_new_passwords_and_the_breach_switch_off_calls_no_range_api()
    {
        var range = new FakeRangeHandler();
        var (host, _, admin) = await StartAsync(On(), services => services.UseFakeRange(range));
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, admin, project, new { password_min_length = 12, breached_password_check = false }), Cancel),
            HttpStatusCode.OK, Cancel);
        range.Requests.Clear();

        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project,
            new { email = "ada@example.com", password = "eleven char" }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
        Assert.Equal("too_short", error.GetProperty("code").GetString());
        Assert.Contains("12", error.GetProperty("detail").GetString(), StringComparison.Ordinal);

        await client.SignUpAsync(project, "ada@example.com", Cancel, "twelve chars");
        Assert.Empty(range.Requests);

        // Switched back on, the range API is asked again; a project in another state is untouched.
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, admin, project, new { breached_password_check = (bool?)null }), Cancel), HttpStatusCode.OK, Cancel);
        await client.SignUpAsync(project, "grace@example.com", Cancel, "twelve chars too");
        Assert.Single(range.Requests);
    }

    [Fact]
    public async Task Resetting_an_override_that_equals_the_default_removes_it_and_writes_one_event()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        // Each override below holds its default's value, stored beside a real change.
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, admin, project, new
        {
            limits = new { email_per_ip = new { max = 20, window_seconds = 3600 } },
            password_min_length = 8,
            breached_password_check = false,
        }), Cancel), HttpStatusCode.OK, Cancel);

        var body = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, admin, project, new { limits = new { email_per_ip = (object?)null }, password_min_length = (int?)null }), Cancel),
            HttpStatusCode.OK, Cancel);

        Assert.True(body.GetProperty("limits").GetProperty("email_per_ip").GetProperty("is_default").GetBoolean());
        Assert.True(body.GetProperty("password_min_length").GetProperty("is_default").GetBoolean());
        Assert.Equal("""{"breached_password_check": false}""", await ScalarAsync<string>(owner, "SELECT overrides::text FROM auth.security_settings", Cancel));
        var payloads = await ColumnAsync(owner, "SELECT payload::text FROM core.outbox_events WHERE type = 'security_settings.updated' ORDER BY occurred_at", Cancel);
        Assert.Equal(2, payloads.Count);
        var payload = JsonDocument.Parse(payloads[1]).RootElement;
        Assert.Equal(["email_per_ip", "password_min_length"], payload.GetProperty("changed").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal((8, 8), (payload.GetProperty("before").GetProperty("password_min_length").GetInt32(), payload.GetProperty("after").GetProperty("password_min_length").GetInt32()));

        // Resetting what is already the default changes nothing and writes nothing.
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, admin, project, new { password_min_length = (int?)null }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'security_settings.updated'", Cancel));
    }

    [Fact]
    public async Task The_breach_check_shows_unavailable_while_the_instance_check_is_off()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var body = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, admin, project, new { breached_password_check = true }), Cancel), HttpStatusCode.OK, Cancel);
        var check = body.GetProperty("breached_password_check");
        Assert.Equal((true, true, false), (check.GetProperty("value").GetBoolean(), check.GetProperty("is_default").GetBoolean(), check.GetProperty("available").GetBoolean()));
    }

    [Fact]
    public async Task The_failure_lock_uses_the_project_values()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        await client.SignUpAsync(project, "ada@example.com", Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, admin, project, new { sign_in_lock = new { max_failures = 2, window_seconds = 3600 } }), Cancel),
            HttpStatusCode.OK, Cancel);

        for (var i = 0; i < 2; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = "ada@example.com", password = $"wrong {i}" }), Cancel),
                HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        }

        using var locked = await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = "ada@example.com", password = UserPassword }), Cancel);
        await ApiTestHost.ProblemAsync(locked, HttpStatusCode.TooManyRequests, "auth.sign_in_throttled");
        Assert.True(int.Parse(locked.Headers.GetValues("Retry-After").Single(), System.Globalization.CultureInfo.InvariantCulture) > 3500);
    }

    [Fact]
    public async Task Deleting_the_project_removes_its_row()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        foreach (var id in new[] { project, other })
        {
            await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, Path, admin, id, new { password_min_length = 10 }), Cancel), HttpStatusCode.OK, Cancel);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);
        for (var i = 0; i < 4; i++)
        {
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        Assert.Equal([other], await ColumnAsync(owner, "SELECT core.typeid('prj', project_id) FROM auth.security_settings", Cancel));
    }

    private static HttpRequestMessage Raw(TestSession session, string project, string json)
    {
        var request = InProject(HttpMethod.Patch, Path, session, project);
        request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        return request;
    }

    private static Task<HttpResponseMessage> SignInAsync(HttpClient client, string project, string peer) =>
        client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = "nobody@example.com", password = "not it" }, peer), Cancel);

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(IReadOnlyDictionary<string, string>? settings = null,
        Action<IServiceCollection>? configure = null) =>
        ProjectTestSupport.StartAsync(postgres, Cancel, settings, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            configure?.Invoke(services);
        });
}
