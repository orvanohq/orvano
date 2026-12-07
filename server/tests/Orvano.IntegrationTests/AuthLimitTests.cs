using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Modules.Auth.Passwords;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The auth limits and the security settings read (spec 0026, AC-1, AC-4, AC-9, AC-12, AC-18).</summary>
public sealed class AuthLimitTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_project_that_never_changed_its_settings_reads_the_instance_defaults()
    {
        var (host, _, admin) = await StartAsync(new Dictionary<string, string> { ["Auth:SignIn:MaxFailures"] = "7" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var body = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/auth/security_settings", admin, project), Cancel), HttpStatusCode.OK, Cancel);

        var limits = body.GetProperty("limits");
        Assert.Equal(
            ["sign_in_per_ip", "sign_up_per_ip", "sign_up_per_email", "email_per_ip", "email_per_email", "passcode_per_email", "oauth_start_per_ip"],
            limits.EnumerateObject().Select(p => p.Name));
        Assert.Equal("30/300", Limit(limits, "sign_in_per_ip"));
        Assert.Equal("20/3600", Limit(limits, "sign_up_per_ip"));
        Assert.Equal("5/3600", Limit(limits, "sign_up_per_email"));
        Assert.Equal("20/3600", Limit(limits, "email_per_ip"));
        Assert.Equal("5/3600", Limit(limits, "email_per_email"));
        Assert.Equal("10/900", Limit(limits, "passcode_per_email"));
        Assert.Equal("30/300", Limit(limits, "oauth_start_per_ip"));
        Assert.All(limits.EnumerateObject(), l => Assert.True(l.Value.GetProperty("is_default").GetBoolean()));
        Assert.Equal(7, body.GetProperty("sign_in_lock").GetProperty("max_failures").GetInt32());
        Assert.Equal(900, body.GetProperty("sign_in_lock").GetProperty("window_seconds").GetInt32());
        Assert.True(body.GetProperty("sign_in_lock").GetProperty("is_default").GetBoolean());
        Assert.Equal(8, body.GetProperty("password_min_length").GetProperty("value").GetInt32());
        Assert.True(body.GetProperty("breached_password_check").GetProperty("value").GetBoolean());
        Assert.False(body.GetProperty("breached_password_check").GetProperty("available").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("updated_at").ValueKind);

        // A viewer reads too.
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/auth/security_settings", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
    }

    [Fact]
    public async Task The_31st_password_sign_in_from_one_address_in_5_minutes_is_refused_before_any_hash_and_others_are_not()
    {
        using var hasher = new TestHasher();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartAsync(limits: true, hasher: hasher, clock: clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (other, _) = await client.ProjectWithKeyAsync(admin, Cancel, "Other");

        for (var i = 0; i < 30; i++)
        {
            // A different email each time, so the failure lock never trips.
            await ApiTestHost.ProblemAsync(await SignInAsync(client, project, $"guess{i}@example.com", "10.0.0.1"), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
            clock.Advance(TimeSpan.FromSeconds(2));
        }

        var verifies = hasher.Verifies;
        var failures = await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sign_in_failures", Cancel);
        using (var refused = await SignInAsync(client, project, "guess30@example.com", "10.0.0.1"))
        {
            var problem = await ApiTestHost.ProblemAsync(refused, HttpStatusCode.TooManyRequests, "auth.rate_limited");
            Assert.Equal("240", refused.Headers.GetValues("Retry-After").Single());
            Assert.Contains("from this address", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        }

        Assert.Equal(verifies, hasher.Verifies);
        Assert.Equal(failures, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sign_in_failures", Cancel));

        // Another address, and the same address in another project, still sign in.
        await ApiTestHost.ProblemAsync(await SignInAsync(client, project, "guess31@example.com", "10.0.0.2"), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        await ApiTestHost.ProblemAsync(await SignInAsync(client, other, "guess31@example.com", "10.0.0.1"), HttpStatusCode.Unauthorized, "auth.invalid_credentials");

        // An IPv6 address counts by its /64.
        for (var i = 0; i < 30; i++)
        {
            using var _ = await SignInAsync(client, project, $"six{i}@example.com", $"2001:db8::{i + 1:x}");
        }

        await ApiTestHost.ProblemAsync(await SignInAsync(client, project, "six@example.com", "2001:db8::ffff"), HttpStatusCode.TooManyRequests, "auth.rate_limited");

        // The window ends 5 minutes after its first request.
        clock.Advance(TimeSpan.FromSeconds(241));
        await ApiTestHost.ProblemAsync(await SignInAsync(client, project, "guess32@example.com", "10.0.0.1"), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
    }

    [Fact]
    public async Task The_limit_is_checked_before_the_failure_lock_and_a_refusal_is_not_stored_with_its_idempotency_key()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, _, admin) = await StartAsync(limits: true, clock: clock,
            more: new Dictionary<string, string> { ["Auth:Limits:Defaults:SignInPerIp:Max"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        // A dry run counts like a real request.
        var dry = Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = "ada@example.com", password = "wrong one" }, "10.0.0.9");
        dry.Headers.Add("Orvano-Dry-Run", "true");
        using (var _ = await client.SendAsync(dry, Cancel))
        {
        }

        using (var _ = await SignInAsync(client, project, "ada@example.com", "10.0.0.9"))
        {
        }

        var keyed = Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = "ada@example.com", password = UserPassword }, "10.0.0.9");
        keyed.Headers.Add("Idempotency-Key", "retry-me");
        await ApiTestHost.ProblemAsync(await client.SendAsync(keyed, Cancel), HttpStatusCode.TooManyRequests, "auth.rate_limited");

        // The window ends: the same key runs again, it was not stored.
        clock.Advance(TimeSpan.FromMinutes(5));
        var again = Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = "ada@example.com", password = UserPassword }, "10.0.0.9");
        again.Headers.Add("Idempotency-Key", "retry-me");
        await ApiTestHost.ProblemAsync(await client.SendAsync(again, Cancel), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
    }

    [Fact]
    public async Task A_repeated_idempotency_key_never_reaches_the_endpoint_and_does_not_count()
    {
        var (host, _, admin) = await StartAsync(limits: true, more: new Dictionary<string, string> { ["Auth:Limits:Defaults:SignInPerIp:Max"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        await client.SignUpAsync(project, "ada@example.com", Cancel);

        HttpRequestMessage SignIn(string key)
        {
            var request = Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = "ada@example.com", password = UserPassword }, "10.0.0.20");
            request.Headers.Add("Idempotency-Key", key);
            return request;
        }

        // The first sign in counts and is stored; its body holds tokens, so the repeat answers without running it.
        using (var first = await client.SendAsync(SignIn("once"), Cancel))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(SignIn("once"), Cancel), HttpStatusCode.Conflict, "idempotency.response_unavailable");

        // The repeat did not count: one more sign in passes, the next is refused.
        using (var second = await client.SendAsync(SignIn("twice"), Cancel))
        {
            Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(SignIn("thrice"), Cancel), HttpStatusCode.TooManyRequests, "auth.rate_limited");
    }

    [Fact]
    public async Task With_limits_off_nothing_is_refused()
    {
        var (host, _, admin) = await StartAsync(more: new Dictionary<string, string> { ["Auth:Limits:Defaults:SignInPerIp:Max"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        for (var i = 0; i < 3; i++)
        {
            await ApiTestHost.ProblemAsync(await SignInAsync(client, project, $"guess{i}@example.com", "10.0.0.1"), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        }
    }

    [Fact]
    public async Task A_bad_limit_setting_stops_startup_naming_the_setting()
    {
        await using var host = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string>
        {
            ["Auth:Limits:Defaults:EmailPerIp:Window"] = "00:02:00",
            ["Auth:Limits:MaxTrackedKeys"] = "10",
        });

        var failure = host.StartupValidationFailure();

        Assert.NotNull(failure);
        Assert.Contains("Auth:Limits:Defaults:EmailPerIp:Window", failure.Message, StringComparison.Ordinal);
        Assert.Contains("Auth:Limits:MaxTrackedKeys", failure.Message, StringComparison.Ordinal);
    }

    private static string Limit(JsonElement limits, string name) =>
        $"{limits.GetProperty(name).GetProperty("max").GetInt32()}/{limits.GetProperty(name).GetProperty("window_seconds").GetInt32()}";

    private static Task<HttpResponseMessage> SignInAsync(HttpClient client, string project, string email, string peer) =>
        client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = "not the password" }, peer), Cancel);

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(IReadOnlyDictionary<string, string>? more = null, bool limits = false,
        TestHasher? hasher = null, ManualClock? clock = null)
    {
        var settings = new Dictionary<string, string>(more ?? new Dictionary<string, string>());
        if (limits)
        {
            settings["Auth:Limits:Enabled"] = "true";
        }

        return ProjectTestSupport.StartAsync(postgres, Cancel, settings, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            if (hasher is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<IPasswordHasher>(hasher));
            }

            if (clock is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            }
        });
    }
}
