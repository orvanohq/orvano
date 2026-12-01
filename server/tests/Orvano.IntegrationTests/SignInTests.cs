using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Modules.Auth.Passwords;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Sign in, passwords and the throttle (spec 0010, AC-5, AC-6, AC-7).</summary>
public sealed class SignInTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_right_password_signs_in_with_any_case_and_outer_spaces_in_the_email()
    {
        var (factory, owner, _) = await StartClaimedAsync();
        await using var _f = factory;

        var session = await factory.SignInAsync(Cancel, email: "  admin@ORVANO.example.com ");

        Assert.Equal(Email, session.Body.GetProperty("account").GetProperty("email").GetString());
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'account.signed_in'", Cancel));
    }

    [Fact]
    public async Task A_wrong_password_and_an_unknown_email_answer_alike_with_one_hash_each_and_only_a_known_email_is_audited()
    {
        using var hasher = new TestHasher();
        var (factory, owner, _) = await StartClaimedAsync(hasher: hasher);
        await using var _f = factory;
        using var client = factory.Client();

        var before = hasher.Verifies;
        var wrong = await ApiTestHost.ProblemAsync(await client.PostAsJsonAsync("/v1/account/sessions", new { email = Email, password = "not the password at all" }, Cancel), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        Assert.Equal(before + 1, hasher.Verifies);
        var unknown = await ApiTestHost.ProblemAsync(await client.PostAsJsonAsync("/v1/account/sessions", new { email = "nobody@orvano.example.com", password = "not the password at all" }, Cancel), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        Assert.Equal(before + 2, hasher.Verifies);

        Assert.Equal(wrong.GetProperty("detail").GetString(), unknown.GetProperty("detail").GetString());
        Assert.Equal(wrong.GetProperty("hint").GetString(), unknown.GetProperty("hint").GetString());
        var accountId = await ScalarAsync<Guid>(owner, "SELECT id FROM auth.accounts", Cancel);
        Assert.Equal(
            [$"anonymous||account|{Orvano.Wire.Ids.AccountId.From(accountId)}"],
            await ColumnAsync(owner, "SELECT concat_ws('|', actor_type, coalesce(actor_id::text, ''), target_type, target_id) FROM core.audit_events WHERE action = 'account.sign_in_failed'", Cancel));
    }

    [Fact]
    public async Task A_new_sign_in_ends_the_session_its_cookie_held_and_counts_it()
    {
        var (factory, owner, claimed) = await StartClaimedAsync();
        await using var _f = factory;
        using var client = factory.Client();

        using var request = Request(HttpMethod.Post, "/v1/account/sessions", claimed, new { email = Email, password = Password }, csrf: false);
        using var response = await client.SendAsync(request, Cancel);
        var fresh = await SessionFromAsync(response, HttpStatusCode.Created, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", claimed), Cancel), HttpStatusCode.Unauthorized, "auth.required");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", fresh), Cancel)).StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions", Cancel));
        Assert.Equal("1", await ScalarAsync<string>(owner, "SELECT payload->>'sessions_ended' FROM core.outbox_events WHERE type = 'account.signed_in' ORDER BY seq DESC LIMIT 1", Cancel));
    }

    [Fact]
    public async Task With_every_slot_busy_and_the_queue_full_sign_in_answers_auth_busy()
    {
        using var hasher = new TestHasher();
        var (factory, _, _) = await StartClaimedAsync(hasher: hasher, more: new Dictionary<string, string> { ["Auth:Password:MaxConcurrentHashes"] = "1" });
        await using var _f = factory;
        hasher.Block();

        // One runs and 8 wait; the 10th finds the queue full.
        // Different emails, so the throttle never steps in: unknown ones each verify the dummy hash.
        var held = Enumerable.Range(0, 9).Select(i => SignInStatusAsync(factory, $"queued{i}@orvano.example.com")).ToList();
        await PipelineTestHost.WaitUntilAsync(() => hasher.Inside == 1, TimeSpan.FromSeconds(10), "the first hash to start");
        await Task.Delay(200, Cancel);

        using var client = factory.Client();
        using var busy = await client.PostAsJsonAsync("/v1/account/sessions", new { email = "tenth@orvano.example.com", password = Password }, Cancel);
        await ApiTestHost.ProblemAsync(busy, HttpStatusCode.ServiceUnavailable, "auth.busy");
        Assert.Equal("1", busy.Headers.GetValues("Retry-After").Single());

        hasher.Release();
        await Task.WhenAll(held);
    }

    [Fact]
    public async Task A_dry_run_sign_in_checks_the_password_but_makes_no_session()
    {
        var (factory, owner, _) = await StartClaimedAsync();
        await using var _f = factory;
        using var client = factory.Client();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/account/sessions") { Content = JsonContent.Create(new { email = Email, password = Password }) };
        request.Headers.Add("Orvano-Dry-Run", "true");

        using var response = await client.SendAsync(request, Cancel);

        var envelope = await JsonAsync(response, HttpStatusCode.OK, Cancel);
        Assert.Null(SetCookie(response));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, envelope.GetProperty("result").GetProperty("csrf_token").ValueKind);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions", Cancel));
    }

    [Fact]
    public async Task An_old_hash_is_upgraded_on_the_next_sign_in()
    {
        var (factory, owner, _) = await StartClaimedAsync();
        await using var _f = factory;
        var old = Argon2idPasswordHasher.HashWith(Password, 19_456, 2);
        await ExecuteAsync(owner, "UPDATE auth.accounts SET password_hash = $1", Cancel, old);

        await factory.SignInAsync(Cancel);

        Assert.StartsWith("$argon2id$v=19$m=65536,t=3,p=1$", await ScalarAsync<string>(owner, "SELECT password_hash FROM auth.accounts", Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Five_failures_lock_the_email_for_one_window_from_the_fifth_attempt_without_hashing()
    {
        using var hasher = new TestHasher();
        var clock = new ManualClock();
        var (factory, owner, _) = await StartClaimedAsync(hasher: hasher, clock: clock);
        await using var _f = factory;
        using var client = factory.Client();

        for (var i = 0; i < 5; i++)
        {
            await ApiTestHost.ProblemAsync(await client.PostAsJsonAsync("/v1/account/sessions", new { email = Email, password = $"wrong password {i}" }, Cancel), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
            clock.Advance(TimeSpan.FromSeconds(10));
        }

        var verifies = hasher.Verifies;
        var audits = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'account.sign_in_failed'", Cancel);
        using (var locked = await client.PostAsJsonAsync("/v1/account/sessions", new { email = Email, password = Password }, Cancel))
        {
            await ApiTestHost.ProblemAsync(locked, HttpStatusCode.TooManyRequests, "auth.sign_in_throttled");
            Assert.Equal("890", locked.Headers.GetValues("Retry-After").Single());
        }

        Assert.Equal(verifies, hasher.Verifies);
        Assert.Equal(audits, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'account.sign_in_failed'", Cancel));

        // Another email is not affected.
        await ApiTestHost.ProblemAsync(await client.PostAsJsonAsync("/v1/account/sessions", new { email = "other@orvano.example.com", password = Password }, Cancel), HttpStatusCode.Unauthorized, "auth.invalid_credentials");

        // The lock ends 15 minutes after the 5th attempt, which was 10 seconds ago.
        clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(11));
        await ApiTestHost.ProblemAsync(await client.PostAsJsonAsync("/v1/account/sessions", new { email = Email, password = Password }, Cancel), HttpStatusCode.TooManyRequests, "auth.sign_in_throttled");
        clock.Advance(TimeSpan.FromSeconds(2));
        await factory.SignInAsync(Cancel);
        Assert.Equal(["other@orvano.example.com"], await ColumnAsync(owner, "SELECT email_key FROM auth.sign_in_failures", Cancel));
    }

    [Fact]
    public async Task Twenty_parallel_wrong_attempts_let_at_most_five_reach_the_hasher()
    {
        using var hasher = new TestHasher();
        var (factory, _, _) = await StartClaimedAsync(hasher: hasher);
        await using var _f = factory;
        var before = hasher.Verifies;

        var statuses = await Task.WhenAll(Enumerable.Range(0, 20).Select(async i =>
        {
            using var client = factory.Client();
            using var response = await client.PostAsJsonAsync("/v1/account/sessions", new { email = Email, password = $"wrong password {i}" }, Cancel);
            return response.StatusCode;
        }));

        Assert.True(hasher.Verifies - before <= 5, $"{hasher.Verifies - before} attempts reached the hasher.");
        Assert.Equal(5, statuses.Count(s => s == HttpStatusCode.Unauthorized));
        Assert.Equal(15, statuses.Count(s => s == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task A_success_clears_the_count_and_dry_run_failures_count_too()
    {
        var (factory, owner, _) = await StartClaimedAsync();
        await using var _f = factory;
        using var client = factory.Client();

        for (var i = 0; i < 4; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/account/sessions") { Content = JsonContent.Create(new { email = Email, password = $"wrong password {i}" }) };
            request.Headers.Add("Orvano-Dry-Run", "true");
            await ApiTestHost.ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        }

        Assert.Equal(4, await ScalarAsync<int>(owner, "SELECT failures FROM auth.sign_in_failures", Cancel));
        await factory.SignInAsync(Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.sign_in_failures", Cancel));
    }

    [Fact]
    public async Task A_lock_survives_a_restart()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using (var first = await Host(owner))
        {
            await first.ClaimAsync(Cancel);
            using var client = first.Client();
            for (var i = 0; i < 5; i++)
            {
                await client.PostAsJsonAsync("/v1/account/sessions", new { email = Email, password = $"wrong password {i}" }, Cancel);
            }
        }

        await using var second = await Host(owner);
        using var again = second.Client();
        await ApiTestHost.ProblemAsync(await again.PostAsJsonAsync("/v1/account/sessions", new { email = Email, password = Password }, Cancel), HttpStatusCode.TooManyRequests, "auth.sign_in_throttled");
    }

    // Review 2026-12-01: sign in input is bounded, and a busy attempt still counts toward the lock.

    [Fact]
    public async Task An_oversized_email_or_password_answers_invalid_credentials_with_one_hash_and_a_bounded_key()
    {
        using var hasher = new TestHasher();
        var (factory, owner, _) = await StartClaimedAsync(hasher: hasher);
        await using var _f = factory;
        using var client = factory.Client();
        var huge = new string('x', 6_000) + "@orvano.example.com";

        var before = hasher.Verifies;
        await ApiTestHost.ProblemAsync(await client.PostAsJsonAsync("/v1/account/sessions", new { email = huge, password = "not the password at all" }, Cancel), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        await ApiTestHost.ProblemAsync(await client.PostAsJsonAsync("/v1/account/sessions", new { email = Email, password = new string('p', 50_000) }, Cancel), HttpStatusCode.Unauthorized, "auth.invalid_credentials");

        Assert.Equal(before + 2, hasher.Verifies);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.sign_in_failures WHERE length(email_key) > 254", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.sign_in_failures WHERE email_key LIKE 'sha256:%'", Cancel));
    }

    [Fact]
    public async Task A_busy_attempt_is_counted_toward_the_lock()
    {
        using var hasher = new TestHasher();
        var (factory, owner, _) = await StartClaimedAsync(hasher: hasher, more: new Dictionary<string, string> { ["Auth:Password:MaxConcurrentHashes"] = "1" });
        await using var _f = factory;
        hasher.Block();
        var held = Enumerable.Range(0, 9).Select(i => SignInStatusAsync(factory, $"queued{i}@orvano.example.com")).ToList();
        await PipelineTestHost.WaitUntilAsync(() => hasher.Inside == 1, TimeSpan.FromSeconds(10), "the first hash to start");
        await Task.Delay(200, Cancel);

        using var client = factory.Client();
        await ApiTestHost.ProblemAsync(await client.PostAsJsonAsync("/v1/account/sessions", new { email = Email, password = Password }, Cancel), HttpStatusCode.ServiceUnavailable, "auth.busy");
        Assert.Equal(1, await ScalarAsync<int>(owner, "SELECT failures FROM auth.sign_in_failures WHERE email_key = 'admin@orvano.example.com'", Cancel));

        hasher.Release();
        await Task.WhenAll(held);
    }

    private static async Task<HttpStatusCode> SignInStatusAsync(OrvanoAppFactory factory, string email)
    {
        using var client = factory.Client();
        using var response = await client.PostAsJsonAsync("/v1/account/sessions", new { email, password = Password }, Cancel);
        return response.StatusCode;
    }

    private static async Task<OrvanoAppFactory> Host(string owner, TestHasher? hasher = null, ManualClock? clock = null, IReadOnlyDictionary<string, string>? more = null) =>
        await PipelineTestHost.Create(owner, settings: Settings(more), clock: clock, consumers: false, configure: services =>
        {
            if (hasher is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<IPasswordHasher>(hasher));
            }
        }).StartAsync(Cancel);

    private async Task<(OrvanoAppFactory Factory, string Owner, TestSession Session)> StartClaimedAsync(TestHasher? hasher = null, ManualClock? clock = null, IReadOnlyDictionary<string, string>? more = null)
    {
        var owner = await postgres.CreateDatabaseAsync();
        var factory = await Host(owner, hasher, clock, more);
        return (factory, owner, await factory.ClaimAsync(Cancel));
    }
}
