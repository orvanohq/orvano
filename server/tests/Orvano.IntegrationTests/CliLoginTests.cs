using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Auth.Sessions;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CliTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The CLI's device code sign in and the CLI login caller (spec 0031, AC-1 to AC-5).</summary>
public sealed partial class CliLoginTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // ---- AC-1: start ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_start_answers_the_codes_and_stores_only_their_hashes_with_no_event()
    {
        var (host, owner, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        var started = await client.StartCliLoginAsync(Cancel, "  orvano CLI on mbp  ");

        Assert.Matches(DeviceCodeShape(), started.DeviceCode);
        Assert.Matches(UserCodeShape(), started.UserCode);
        Assert.Equal(OrvanoAppFactory.TestPublicUrl + "/console/device/", started.Body.GetProperty("verification_url").GetString());
        Assert.Equal(600, started.Body.GetProperty("expires_in").GetInt32());
        Assert.Equal(5, started.Body.GetProperty("interval").GetInt32());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.cli_logins WHERE device_code_hash = $1 AND status = 'pending' AND client_name = 'orvano CLI on mbp'", Cancel, System.Security.Cryptography.SHA256.HashData(System.Buffers.Text.Base64Url.DecodeFromChars(started.DeviceCode))));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.cli_logins WHERE position(convert_to($1, 'UTF8') in user_code_hash) > 0 OR position(convert_to($2, 'UTF8') in device_code_hash) > 0", Cancel,
            started.UserCode.Replace("-", "", StringComparison.Ordinal), started.DeviceCode[..12]));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
    }

    [Theory]
    [InlineData("", "required")]
    [InlineData("   ", "required")]
    [InlineData("a\u202Eb", "invalid_format")]
    [InlineData("a\nb", "invalid_format")]
    [InlineData("a\u2028b", "invalid_format")]
    public async Task A_bad_client_name_answers_400(string name, string code)
    {
        var (host, _, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();

        var problem = await ProblemAsync(await client.SendAsync(StartCliLogin(name), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");

        var error = problem.GetProperty("errors")[0];
        Assert.Equal(("client_name", code), (error.GetProperty("field").GetString(), error.GetProperty("code").GetString()));
    }

    [Fact]
    public async Task A_client_name_over_100_characters_answers_400_too_long()
    {
        var (host, _, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();

        var problem = await ProblemAsync(await client.SendAsync(StartCliLogin(new string('a', 101)), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("too_long", problem.GetProperty("errors")[0].GetProperty("code").GetString());
        await client.StartCliLoginAsync(Cancel, new string('a', 100));
    }

    [Fact]
    public async Task An_address_or_a_v6_network_with_ten_pending_requests_gets_429_with_retry_after()
    {
        var (host, _, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        for (var i = 0; i < 10; i++)
        {
            await client.StartCliLoginAsync(Cancel, peer: "203.0.113.5");
            await client.StartCliLoginAsync(Cancel, peer: $"2001:db8:1:2::{i + 1:x}");
        }

        foreach (var peer in new[] { "203.0.113.5", "2001:db8:1:2::ffff" })
        {
            using var refused = await client.SendAsync(StartCliLogin(peer: peer), Cancel);
            await ProblemAsync(refused, HttpStatusCode.TooManyRequests, "auth.cli_login_throttled");
            var retry = int.Parse(refused.Headers.GetValues("Retry-After").Single(), CultureInfo.InvariantCulture);
            Assert.InRange(retry, 1, 600);
        }

        // Another address, and another /64, still start.
        await client.StartCliLoginAsync(Cancel, peer: "203.0.113.6");
        await client.StartCliLoginAsync(Cancel, peer: "2001:db8:1:3::1");
    }

    [Fact]
    public async Task A_start_or_exchange_over_plain_http_to_a_public_host_answers_https_required()
    {
        var (host, owner, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();

        foreach (var request in new[] { StartCliLogin(peer: "10.0.0.5"), Exchange(new string('a', 43), peer: "10.0.0.5") })
        {
            using (request)
            {
                request.Headers.Host = "orvano.example.com";
                request.Headers.Add("X-Forwarded-Proto", "http");
                await ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.BadRequest, "auth.https_required");
            }
        }

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.cli_logins", Cancel));
    }

    [Fact]
    public async Task A_dry_run_start_answers_codes_that_were_never_stored()
    {
        var (host, owner, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();

        using var request = StartCliLogin();
        request.Headers.Add("Orvano-Dry-Run", "true");
        var envelope = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal(200, envelope.GetProperty("status").GetInt32());
        Assert.Matches(DeviceCodeShape(), envelope.GetProperty("result").GetProperty("device_code").GetString()!);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.cli_logins", Cancel));
    }

    // ---- AC-2: read, approve, deny ----------------------------------------------------------------------------------

    [Fact]
    public async Task The_console_reads_a_pending_request_by_its_code_in_any_case_and_approves_it_once()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var started = await client.StartCliLoginAsync(Cancel, peer: "198.51.100.7");
        var loose = " " + started.UserCode.Replace("-", " ", StringComparison.Ordinal).ToLowerInvariant() + " ";

        var read = await JsonAsync(await client.SendAsync(LookUp(admin, loose), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal((started.UserCode, ClientName, "198.51.100.7", "pending"),
            (read.GetProperty("user_code").GetString(), read.GetProperty("client_name").GetString(), read.GetProperty("client_ip").GetString(), read.GetProperty("status").GetString()));
        Assert.True(read.TryGetProperty("approver_ip", out _));

        var approved = await JsonAsync(await client.SendAsync(Decide(admin, started.UserCode.Replace("-", "", StringComparison.Ordinal)), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("approved", approved.GetProperty("status").GetString());
        Assert.Equal([admin.AccountId], await ColumnAsync(owner, "SELECT core.typeid('acc', account_id) FROM auth.cli_logins WHERE status = 'approved' AND decided_at IS NOT NULL", Cancel));
        Assert.Equal(["cli_login.approved"], await ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE type LIKE 'cli_login.%'", Cancel));
        Assert.Equal(["{\"status\": \"approved\", \"client_name\": \"orvano CLI on test\"}"], await ColumnAsync(owner, "SELECT (diff->'after')::text FROM core.audit_events WHERE action = 'cli_login.approved'", Cancel));

        // A decided request: the read answers 404, a second decision 409.
        await ProblemAsync(await client.SendAsync(LookUp(admin, started.UserCode), Cancel), HttpStatusCode.NotFound, "auth.cli_login_not_found");
        await ProblemAsync(await client.SendAsync(Decide(admin, started.UserCode, "deny"), Cancel), HttpStatusCode.Conflict, "auth.cli_login_decided");
    }

    [Fact]
    public async Task A_denied_request_answers_403_to_its_exchange_then_404()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var started = await client.StartCliLoginAsync(Cancel);

        var denied = await JsonAsync(await client.SendAsync(Decide(admin, started.UserCode, "deny"), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("denied", denied.GetProperty("status").GetString());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'cli_login.denied'", Cancel));

        await ProblemAsync(await client.SendAsync(Exchange(started.DeviceCode), Cancel), HttpStatusCode.Forbidden, "auth.cli_login_denied");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.cli_logins", Cancel));
        await ProblemAsync(await client.SendAsync(Exchange(started.DeviceCode), Cancel), HttpStatusCode.NotFound, "auth.cli_login_not_found");
    }

    [Fact]
    public async Task The_eleventh_unknown_code_in_fifteen_minutes_answers_429_and_a_decided_read_is_no_miss()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var started = await client.StartCliLoginAsync(Cancel);
        await client.SendAsync(Decide(admin, started.UserCode), Cancel);
        for (var i = 0; i < 5; i++)
        {
            // Reads of a decided request do not count.
            await ProblemAsync(await client.SendAsync(LookUp(admin, started.UserCode), Cancel), HttpStatusCode.NotFound, "auth.cli_login_not_found");
        }

        for (var i = 0; i < 10; i++)
        {
            await ProblemAsync(await client.SendAsync(LookUp(admin, i % 2 == 0 ? "BBBB-BBBB" : "not a code"), Cancel), HttpStatusCode.NotFound, "auth.cli_login_not_found");
        }

        using var refused = await client.SendAsync(Decide(admin, "BBBB-BBBB"), Cancel);
        await ProblemAsync(refused, HttpStatusCode.TooManyRequests, "auth.cli_login_throttled");
        Assert.True(int.Parse(refused.Headers.GetValues("Retry-After").Single(), CultureInfo.InvariantCulture) >= 1);
    }

    [Fact]
    public async Task Approve_and_deny_need_the_csrf_header_and_a_console_session()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var started = await client.StartCliLoginAsync(Cancel);
        var cli = await client.CliLoginAsync(admin, Cancel, "another CLI");

        await ProblemAsync(await client.SendAsync(Request(HttpMethod.Post, $"/v1/account/cli_logins/{started.UserCode}/approve", admin, csrf: false), Cancel), HttpStatusCode.Forbidden, "auth.csrf_failed");
        foreach (var request in new[]
        {
            WithCli(HttpMethod.Get, $"/v1/account/cli_logins/{started.UserCode}", cli.Token),
            WithCli(HttpMethod.Post, $"/v1/account/cli_logins/{started.UserCode}/approve", cli.Token),
            WithCli(HttpMethod.Post, $"/v1/account/cli_logins/{started.UserCode}/deny", cli.Token),
        })
        {
            await ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        }
    }

    // ---- AC-3: exchange ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_approved_exchange_answers_the_token_once_with_its_session_event_and_audit_row()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var started = await client.StartCliLoginAsync(Cancel);
        await client.SendAsync(Decide(admin, started.UserCode), Cancel);

        var body = await JsonAsync(await client.SendAsync(Exchange(started.DeviceCode, peer: "192.0.2.44"), Cancel), HttpStatusCode.OK, Cancel);

        var token = body.GetProperty("token").GetString()!;
        Assert.Matches(TokenShape(), token);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("csrf_token").ValueKind);
        Assert.Equal("cli", body.GetProperty("session").GetProperty("kind").GetString());
        Assert.Equal(("admin", "member", 0), (body.GetProperty("role").GetString(), body.GetProperty("access").GetString(), body.GetProperty("sessions_ended").GetInt32()));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions WHERE kind = 'cli' AND client_name = $1 AND token_hash = $2 AND host(ip) = '192.0.2.44'", Cancel, ClientName, UserTestSupport.Sha256(token)));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.cli_logins", Cancel));
        Assert.Equal(["{\"via\": \"cli\", \"client_name\": \"orvano CLI on test\", \"sessions_ended\": 0, \"ended_client_names\": []}"],
            await ColumnAsync(owner, "SELECT jsonb_build_object('via', payload->'via', 'client_name', payload->'client_name', 'sessions_ended', payload->'sessions_ended', 'ended_client_names', payload->'ended_client_names')::text FROM core.outbox_events WHERE type = 'account.signed_in' AND payload->>'via' = 'cli'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'account.signed_in' AND diff->'after'->>'via' = 'cli' AND host(ip) = '192.0.2.44'", Cancel));

        await ProblemAsync(await client.SendAsync(Exchange(started.DeviceCode), Cancel), HttpStatusCode.NotFound, "auth.cli_login_not_found");
    }

    [Fact]
    public async Task A_pending_exchange_answers_409_and_an_early_poll_slows_the_interval_down()
    {
        var clock = new ManualClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var started = await client.StartCliLoginAsync(Cancel);

        using (var pending = await client.SendAsync(Exchange(started.DeviceCode), Cancel))
        {
            await ProblemAsync(pending, HttpStatusCode.Conflict, "auth.cli_login_pending");
            Assert.Equal("5", pending.Headers.GetValues("Retry-After").Single());
        }

        // One second of tolerance: four seconds later is on time.
        clock.Advance(TimeSpan.FromSeconds(4));
        await ProblemAsync(await client.SendAsync(Exchange(started.DeviceCode), Cancel), HttpStatusCode.Conflict, "auth.cli_login_pending");

        clock.Advance(TimeSpan.FromSeconds(2));
        using (var early = await client.SendAsync(Exchange(started.DeviceCode), Cancel))
        {
            await ProblemAsync(early, HttpStatusCode.TooManyRequests, "auth.cli_login_slow_down");
            Assert.Equal("10", early.Headers.GetValues("Retry-After").Single());
        }

        Assert.Equal(10, await ScalarAsync<int>(owner, "SELECT interval_seconds FROM auth.cli_logins", Cancel));
        clock.Advance(TimeSpan.FromSeconds(10));
        await client.SendAsync(Decide(admin, started.UserCode), Cancel);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Exchange(started.DeviceCode), Cancel)).StatusCode);
    }

    [Fact]
    public async Task An_unknown_malformed_or_expired_device_code_answers_404()
    {
        var clock = new ManualClock();
        var (host, _, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var started = await client.StartCliLoginAsync(Cancel);
        await client.SendAsync(Decide(admin, started.UserCode), Cancel);

        await ProblemAsync(await client.SendAsync(Exchange("short"), Cancel), HttpStatusCode.NotFound, "auth.cli_login_not_found");
        await ProblemAsync(await client.SendAsync(Exchange(new string('A', 43)), Cancel), HttpStatusCode.NotFound, "auth.cli_login_not_found");
        clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        await ProblemAsync(await client.SendAsync(Exchange(started.DeviceCode), Cancel), HttpStatusCode.NotFound, "auth.cli_login_not_found");
        await ProblemAsync(await client.SendAsync(LookUp(admin, started.UserCode), Cancel), HttpStatusCode.NotFound, "auth.cli_login_not_found");
    }

    [Fact]
    public async Task A_password_changed_after_the_approval_ends_the_approval()
    {
        var clock = new ManualClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var started = await client.StartCliLoginAsync(Cancel);
        await client.SendAsync(Decide(admin, started.UserCode), Cancel);
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Patch, "/v1/account", admin, new { current_password = Password, new_password = "another horse battery staple" }), Cancel)).StatusCode);

        await ProblemAsync(await client.SendAsync(Exchange(started.DeviceCode), Cancel), HttpStatusCode.NotFound, "auth.cli_login_not_found");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions WHERE kind = 'cli'", Cancel));
    }

    [Fact]
    public async Task An_exchange_waits_for_the_account_before_it_holds_the_request_so_a_reset_cannot_deadlock_with_it()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var started = await client.StartCliLoginAsync(Cancel);
        await client.SendAsync(Decide(admin, started.UserCode), Cancel);

        // The reset's first lock, then the exchange, then the reset's delete of the account's requests.
        await using var reset = new NpgsqlConnection(owner);
        await reset.OpenAsync(Cancel);
        await using var transaction = await reset.BeginTransactionAsync(Cancel);
        await using (var account = new NpgsqlCommand("SELECT 1 FROM auth.accounts FOR UPDATE", reset, transaction))
        {
            await account.ExecuteNonQueryAsync(Cancel);
        }

        var exchange = client.SendAsync(Exchange(started.DeviceCode), Cancel);
        for (var i = 0; await ScalarAsync<long>(postgres.SuperuserFor(owner), "SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND datname = current_database()", Cancel) == 0; i++)
        {
            Assert.True(i < 400, "The exchange never waited for the account.");
            await Task.Delay(25, Cancel);
        }

        await using (var delete = new NpgsqlCommand("SET LOCAL lock_timeout = '500ms'; DELETE FROM auth.cli_logins", reset, transaction))
        {
            await delete.ExecuteNonQueryAsync(Cancel);
        }

        await transaction.CommitAsync(Cancel);
        await ProblemAsync(await exchange, HttpStatusCode.NotFound, "auth.cli_login_not_found");
    }

    [Fact]
    public async Task Two_concurrent_exchanges_of_one_approved_request_give_exactly_one_token()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var started = await client.StartCliLoginAsync(Cancel);
        await client.SendAsync(Decide(admin, started.UserCode), Cancel);

        var answers = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => client.SendAsync(Exchange(started.DeviceCode), Cancel)));

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.NotFound], answers.Select(a => a.StatusCode).Order());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions WHERE kind = 'cli'", Cancel));
        foreach (var answer in answers)
        {
            answer.Dispose();
        }
    }

    [Fact]
    public async Task A_dry_run_exchange_answers_a_null_token_and_writes_nothing()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var started = await client.StartCliLoginAsync(Cancel);
        await client.SendAsync(Decide(admin, started.UserCode), Cancel);
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);

        using var request = Exchange(started.DeviceCode);
        request.Headers.Add("Orvano-Dry-Run", "true");
        var envelope = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal(JsonValueKind.Null, envelope.GetProperty("result").GetProperty("token").ValueKind);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions WHERE kind = 'cli'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.cli_logins WHERE last_polled_at IS NULL", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Exchange(started.DeviceCode), Cancel)).StatusCode);
    }

    // ---- AC-4: the CLI login caller ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_cli_login_calls_management_endpoints_as_its_account_with_no_csrf_header()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var cli = await client.CliLoginAsync(admin, Cancel);

        var session = await JsonAsync(await client.SendAsync(WithCli(HttpMethod.Get, "/v1/account/session", cli.Token), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(("cli", admin.AccountId), (session.GetProperty("session").GetProperty("kind").GetString(), session.GetProperty("account").GetProperty("id").GetString()));
        Assert.Equal(JsonValueKind.Null, session.GetProperty("csrf_token").ValueKind);

        var project = await JsonAsync(await client.SendAsync(WithCli(HttpMethod.Post, "/v1/projects", cli.Token, new { name = "From the CLI" }), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Equal([$"account:{admin.AccountId}"], await ColumnAsync(owner, "SELECT actor_type || ':' || core.typeid('acc', actor_id) FROM core.outbox_events WHERE type = 'project.created'", Cancel));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithCli(HttpMethod.Get, "/v1/db/default/schema", cli.Token, project: project.GetProperty("id").GetString()), Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_cli_login_gets_403_on_client_and_server_endpoints_and_on_console_only_account_endpoints()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var cli = await client.CliLoginAsync(admin, Cancel);
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        foreach (var request in new[]
        {
            WithCli(HttpMethod.Get, "/v1/api_key", cli.Token, project: project),
            WithCli(HttpMethod.Get, "/v1/auth/session", cli.Token, project: project),
            WithCli(HttpMethod.Patch, "/v1/account", cli.Token, new { name = "Renamed" }),
            WithCli(HttpMethod.Delete, "/v1/account/sessions", cli.Token),
        })
        {
            await ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        }
    }

    [Fact]
    public async Task A_viewers_cli_login_gets_role_required_on_a_change()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        var cli = await client.CliLoginAsync(viewer, Cancel);

        Assert.Equal("viewer", cli.Body.GetProperty("role").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithCli(HttpMethod.Get, "/v1/projects", cli.Token), Cancel)).StatusCode);
        await ProblemAsync(await client.SendAsync(WithCli(HttpMethod.Post, "/v1/projects", cli.Token, new { name = "Nope" }), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
    }

    [Theory]
    [InlineData("orl_0000000000000000000000000000000000000000000000")]
    [InlineData("orl_short")]
    [InlineData("orl_ABCDEFGHJKMNPQRSTVWXYZ0123456789ABCDEFGHJKMNPQRS")]
    public async Task An_unknown_or_malformed_cli_token_answers_401_with_the_bearer_challenge(string token)
    {
        var (host, _, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();

        using var response = await client.SendAsync(WithCli(HttpMethod.Get, "/v1/account/session", token), Cancel);

        var problem = await ProblemAsync(response, HttpStatusCode.Unauthorized, "auth.cli_token_invalid");
        Assert.Contains("orvano login", problem.GetProperty("hint").GetString(), StringComparison.Ordinal);
        Assert.Equal("Bearer error=\"invalid_token\"", response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task A_cli_login_ends_thirty_days_after_its_last_use_and_ninety_days_after_its_start()
    {
        var clock = new ManualClock();
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var steady = await client.CliLoginAsync(admin, Cancel, "steady");
        var idle = await client.CliLoginAsync(admin, Cancel, "idle");

        foreach (var gap in new[] { 29, 29, 29 })
        {
            clock.Advance(TimeSpan.FromDays(gap));
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithCli(HttpMethod.Get, "/v1/account/session", steady.Token), Cancel)).StatusCode);
        }

        await ProblemAsync(await client.SendAsync(WithCli(HttpMethod.Get, "/v1/account/session", idle.Token), Cancel), HttpStatusCode.Unauthorized, "auth.cli_token_invalid");
        clock.Advance(TimeSpan.FromDays(3) + TimeSpan.FromSeconds(1));
        await ProblemAsync(await client.SendAsync(WithCli(HttpMethod.Get, "/v1/account/session", steady.Token), Cancel), HttpStatusCode.Unauthorized, "auth.cli_token_invalid");

        // The daily trim deletes both, and the console session the admin left idle.
        await host.EnqueueJobAsync(AuthJobs.TrimSessions, NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions", Cancel));
    }

    [Fact]
    public async Task Ending_a_cli_login_writes_signed_out_and_leaves_the_console_session()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var cli = await client.CliLoginAsync(admin, Cancel);

        using var ended = await client.SendAsync(WithCli(HttpMethod.Delete, "/v1/account/session", cli.Token), Cancel);

        Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
        Assert.Null(SetCookie(ended));
        await ProblemAsync(await client.SendAsync(WithCli(HttpMethod.Get, "/v1/account/session", cli.Token), Cancel), HttpStatusCode.Unauthorized, "auth.cli_token_invalid");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", admin), Cancel)).StatusCode);
        Assert.Equal(["false|1"], await ColumnAsync(owner, "SELECT (payload->>'all') || '|' || (payload->>'sessions_ended') FROM core.outbox_events WHERE type = 'account.signed_out'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'account.signed_out'", Cancel));
    }

    [Fact]
    public async Task A_dry_run_end_of_a_cli_login_ends_nothing()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var cli = await client.CliLoginAsync(admin, Cancel);

        using var request = WithCli(HttpMethod.Delete, "/v1/account/session", cli.Token);
        request.Headers.Add("Orvano-Dry-Run", "true");
        var envelope = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal(204, envelope.GetProperty("status").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithCli(HttpMethod.Get, "/v1/account/session", cli.Token), Cancel)).StatusCode);
    }

    // ---- AC-5: the cap and the ends ---------------------------------------------------------------------------------

    [Fact]
    public async Task The_exchange_past_the_cap_ends_the_least_recently_used_cli_login_and_never_a_console_session()
    {
        var clock = new ManualClock();
        var (host, owner, admin) = await StartAsync(clock, new Dictionary<string, string> { ["Auth:CliSessions:MaxPerAccount"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var first = await client.CliLoginAsync(admin, Cancel, "first");
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = await client.CliLoginAsync(admin, Cancel, "second");
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithCli(HttpMethod.Get, "/v1/account/session", first.Token), Cancel)).StatusCode);

        var third = await client.CliLoginAsync(admin, Cancel, "third");

        Assert.Equal(1, third.Body.GetProperty("sessions_ended").GetInt32());
        Assert.Equal(["second"], third.Body.GetProperty("ended_client_names").EnumerateArray().Select(n => n.GetString()!));
        await ProblemAsync(await client.SendAsync(WithCli(HttpMethod.Get, "/v1/account/session", second.Token), Cancel), HttpStatusCode.Unauthorized, "auth.cli_token_invalid");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithCli(HttpMethod.Get, "/v1/account/session", first.Token), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", admin), Cancel)).StatusCode);
        Assert.Equal(["[\"second\"]"], await ColumnAsync(owner, "SELECT (payload->'ended_client_names')::text FROM core.outbox_events WHERE type = 'account.signed_in' AND payload->>'client_name' = 'third'", Cancel));
    }

    [Fact]
    public async Task Sign_out_everywhere_ends_every_cli_login_and_every_approved_request()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var cli = await client.CliLoginAsync(admin, Cancel);
        var approved = await client.StartCliLoginAsync(Cancel);
        await client.SendAsync(Decide(admin, approved.UserCode), Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, "/v1/account/sessions", admin), Cancel)).StatusCode);

        await ProblemAsync(await client.SendAsync(WithCli(HttpMethod.Get, "/v1/account/session", cli.Token), Cancel), HttpStatusCode.Unauthorized, "auth.cli_token_invalid");
        await ProblemAsync(await client.SendAsync(Exchange(approved.DeviceCode), Cancel), HttpStatusCode.NotFound, "auth.cli_login_not_found");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions", Cancel));
    }

    [Fact]
    public async Task A_password_reset_from_the_host_command_ends_every_cli_login()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var cli = await client.CliLoginAsync(admin, Cancel);
        var approved = await client.StartCliLoginAsync(Cancel);
        await client.SendAsync(Decide(admin, approved.UserCode), Cancel);

        var (code, _, error) = await RunAccountCommandAsync(owner, ["account", "reset-password", "--email", Email, "--password-stdin"], "another horse battery staple\n");

        Assert.True(code == 0, error);
        await ProblemAsync(await client.SendAsync(WithCli(HttpMethod.Get, "/v1/account/session", cli.Token), Cancel), HttpStatusCode.Unauthorized, "auth.cli_token_invalid");
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.cli_logins", Cancel));
    }

    [Fact]
    public async Task The_console_session_cap_counts_console_sessions_only()
    {
        var (host, _, admin) = await StartAsync(more: new Dictionary<string, string> { ["Auth:Sessions:MaxPerAccount"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var cli = await client.CliLoginAsync(admin, Cancel);

        await host.SignInAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithCli(HttpMethod.Get, "/v1/account/session", cli.Token), Cancel)).StatusCode);
    }

    private async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(ManualClock? clock = null, IReadOnlyDictionary<string, string>? more = null)
    {
        var owner = await postgres.CreateDatabaseAsync();
        var host = await PipelineTestHost.Create(owner, settings: Settings(more), clock: clock, consumers: false).StartAsync(Cancel);
        return (host, owner, await host.ClaimAsAdminAsync(Cancel));
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{43}$")]
    private static partial Regex DeviceCodeShape();

    [GeneratedRegex("^[BCDFGHJKLMNPQRSTVWXZ]{4}-[BCDFGHJKLMNPQRSTVWXZ]{4}$")]
    private static partial Regex UserCodeShape();

    [GeneratedRegex("^orl_[0-9a-hjkmnp-tv-z]{48}$")]
    private static partial Regex TokenShape();
}
