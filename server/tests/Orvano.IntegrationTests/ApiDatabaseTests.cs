using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Database;
using Orvano.Wire;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The parts of spec 0006 that need Postgres: the audit row's request ID and IP, cursor paging, idempotency keys
/// (AC-11 to AC-15) and dry runs (AC-16, AC-17), against the probe endpoints.
/// </summary>
public sealed class ApiDatabaseTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private readonly ManualClock _clock = new();
    private readonly ScriptedIdempotencyFaults _faults = new();
    private OrvanoAppFactory _factory = null!;
    private string _owner = "";
    private ProjectId _project;
    private Actor _caller = null!;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private ProbeCounters Counters => _factory.Services.GetRequiredService<ProbeCounters>();

    private ProbeGate Gate => _factory.Services.GetRequiredService<ProbeGate>();

    public async ValueTask InitializeAsync()
    {
        _owner = await postgres.CreateDatabaseAsync();
        _factory = await Create(_owner, new Dictionary<string, string>
        {
            ["Api:Idempotency:MaxStoredBodyBytes"] = "1024",
        }, services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton<IIdempotencyFaults>(_faults);
        }).StartAsync(Cancel);

        await ProbeDatabase.CreateSharedAsync(_owner, _factory.Services.GetRequiredService<DatabaseLogins>().AppUser, Cancel);
        var organization = await SeedOrganizationAsync(_owner, Cancel);
        _project = await CreatedProjectAsync(_factory.Services, organization, "Probes", Cancel);
        await ProbeDatabase.CreateForProjectAsync(_factory.Services, _project, Cancel);
        _caller = NewAccount();
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    // ---- Spec 0041: a claim renewed while its body streams -------------------------------------------------------

    [Fact]
    public async Task A_retry_that_read_an_expired_lock_never_takes_over_a_claim_renewed_since()
    {
        var store = _factory.Services.GetRequiredService<IdempotencyStore>();
        var options = new IdempotencyOptions();
        byte[] scope = [1, 2, 3], hash = [4, 5, 6];
        var now = _clock.GetUtcNow();
        var held = Assert.IsType<ClaimOutcome.Claimed>(await store.ClaimAsync(scope, "renewed", hash, now, options, Cancel));
        var later = now + options.ClaimLock + TimeSpan.FromSeconds(1);

        // A statement trigger holds the retry between its read of the old lock and its takeover, and the renewal lands there.
        await ExecuteAsync(_owner, """
            CREATE FUNCTION core.test_pause() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_advisory_xact_lock(4107); RETURN NULL; END $$;
            CREATE TRIGGER test_pause BEFORE UPDATE ON core.idempotency_keys FOR EACH STATEMENT EXECUTE FUNCTION core.test_pause();
            """, Cancel);
        await using var connection = new NpgsqlConnection(_owner);
        await connection.OpenAsync(Cancel);
        await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(4107)", connection))
        {
            await hold.ExecuteNonQueryAsync(Cancel);
        }

        var retry = store.ClaimAsync(scope, "renewed", hash, later, options, Cancel);
        await PipelineTestHost.WaitUntilAsync(() => ScalarAsync<bool>(_owner,
            "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND objid = 4107 AND NOT granted)", Cancel), TimeSpan.FromSeconds(4), "the retry to reach its takeover");
        await using (var renew = new NpgsqlCommand("UPDATE core.idempotency_keys SET locked_until = $2 WHERE id = $1", connection))
        {
            renew.Parameters.AddWithValue(held.Id);
            renew.Parameters.AddWithValue(later + options.ClaimLock);
            Assert.Equal(1, await renew.ExecuteNonQueryAsync(Cancel));
        }

        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(4107)", connection))
        {
            await release.ExecuteNonQueryAsync(Cancel);
        }

        Assert.IsType<ClaimOutcome.InProgress>(await retry);
        Assert.Equal(held.Token, await ScalarAsync<Guid>(_owner, "SELECT claim_token FROM core.idempotency_keys WHERE key = 'renewed'", Cancel));
    }

    [Fact]
    public async Task A_late_renewal_never_moves_a_claims_lock_back()
    {
        var store = _factory.Services.GetRequiredService<IdempotencyStore>();
        var now = _clock.GetUtcNow();
        var held = Assert.IsType<ClaimOutcome.Claimed>(await store.ClaimAsync([1, 2, 3], "late", [4, 5, 6], now, new IdempotencyOptions(), Cancel));

        await store.ExtendAsync(held.Id, held.Token, now.AddMinutes(10), Cancel);
        await store.ExtendAsync(held.Id, held.Token, now.AddMinutes(5), Cancel);

        Assert.Equal(now.AddMinutes(10).UtcDateTime, await ScalarAsync<DateTime>(_owner, "SELECT locked_until FROM core.idempotency_keys WHERE key = 'late'", Cancel));
    }

    // ---- AC-3: the audit row stores the request ID and IP ----------------------------------------------------

    [Fact]
    public async Task An_audit_row_written_in_a_handler_stores_the_request_id_and_client_ip()
    {
        using var client = _factory.CreateClient();
        using var response = await client.SendAsync(Probe("tenant", "audited", peer: "203.0.113.20"), Cancel);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var requestId = RequestId.Parse(response.Headers.GetValues("Orvano-Request-Id").Single(), null);
        Assert.Equal(requestId.Value, await ScalarAsync<Guid>(_owner, "SELECT request_id FROM core.audit_events WHERE action = 'probe.created'", Cancel));
        Assert.Equal("203.0.113.20", await ScalarAsync<string>(_owner, "SELECT host(ip) FROM core.audit_events WHERE action = 'probe.created'", Cancel));
    }

    // ---- AC-10: paging ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Walking_120_rows_by_cursor_returns_each_once_in_order_while_rows_are_added()
    {
        await SeedRowsAsync("a", 120);
        using var client = _factory.CreateClient();
        var seen = new List<string>();
        var sizes = new List<int>();
        string? cursor = null;

        do
        {
            using var response = await client.GetAsync($"/v1/test/rows?filter=a&limit=50{(cursor is null ? "" : "&cursor=" + cursor)}", Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var page = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
            var data = page.RootElement.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("id").GetString()!).ToList();
            sizes.Add(data.Count);
            seen.AddRange(data);
            cursor = page.RootElement.GetProperty("next_cursor").GetString();
            if (sizes.Count == 1)
            {
                await SeedRowsAsync("a", 10);
            }
        }
        while (cursor is not null);

        Assert.Equal([50, 50, 20], sizes);
        Assert.Equal(120, seen.Distinct().Count());
        Assert.Equal(seen.OrderByDescending(id => Guid.Parse(id)), seen.Select(id => id));
    }

    [Theory]
    [InlineData("limit=0")]
    [InlineData("limit=201")]
    [InlineData("limit=abc")]
    [InlineData("limit=-1")]
    public async Task A_limit_outside_1_to_200_is_refused(string query)
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync($"/v1/test/rows?filter=a&{query}", Cancel);

        await ProblemAsync(response, HttpStatusCode.BadRequest, "pagination.limit_invalid");
    }

    [Theory]
    [InlineData("not-base64!")]
    [InlineData("eyJ2IjoyfQ")]
    public async Task A_cursor_that_does_not_decode_is_refused(string cursor)
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync($"/v1/test/rows?filter=a&cursor={cursor}", Cancel);

        var body = await ProblemAsync(response, HttpStatusCode.BadRequest, "pagination.cursor_invalid");
        Assert.Equal("Start again without cursor.", body.GetProperty("hint").GetString());
    }

    [Fact]
    public async Task A_cursor_from_one_filter_is_refused_with_another()
    {
        await SeedRowsAsync("b", 3);
        using var client = _factory.CreateClient();
        using var first = await client.GetAsync("/v1/test/rows?filter=b&limit=1", Cancel);
        using var page = JsonDocument.Parse(await first.Content.ReadAsStringAsync(Cancel));
        var cursor = page.RootElement.GetProperty("next_cursor").GetString();

        using var same = await client.GetAsync($"/v1/test/rows?filter=b&limit=1&cursor={cursor}", Cancel);
        using var other = await client.GetAsync($"/v1/test/rows?filter=c&limit=1&cursor={cursor}", Cancel);

        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        await ProblemAsync(other, HttpStatusCode.BadRequest, "pagination.cursor_invalid");
    }

    // ---- AC-11: replay ----------------------------------------------------------------------------------------

    [Fact]
    public async Task The_same_post_twice_with_one_key_makes_one_row_and_replays_the_answer()
    {
        using var client = _factory.CreateClient();
        using var first = await client.SendAsync(Probe("tenant", "once", key: "key-replay"), Cancel);
        using var second = await client.SendAsync(Probe("tenant", "once", key: "key-replay"), Cancel);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(Cancel), await second.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(first.Headers.Location, second.Headers.Location);
        Assert.Equal(first.Content.Headers.ContentType, second.Content.Headers.ContentType);
        Assert.Equal("true", second.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.False(first.Headers.Contains("Idempotency-Replayed"));
        Assert.NotEqual(first.Headers.GetValues("Orvano-Request-Id").Single(), second.Headers.GetValues("Orvano-Request-Id").Single());
        Assert.Equal(1, Counters["tenant"]);
        Assert.Equal(1L, (await ProbeDatabase.CountAsync(postgres.SuperuserFor(_owner), _project, Cancel)).Project);
    }

    [Fact]
    public async Task A_delete_twice_with_one_key_answers_204_twice_and_runs_once()
    {
        using var client = _factory.CreateClient();
        var path = $"/v1/test/widgets/{Guid.CreateVersion7()}";
        using var first = await client.SendAsync(WithKey(Request(HttpMethod.Delete, path, actor: _caller), "key-delete"), Cancel);
        using var second = await client.SendAsync(WithKey(Request(HttpMethod.Delete, path, actor: _caller), "key-delete"), Cancel);

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        Assert.Equal(1, Counters["delete"]);
    }

    [Fact]
    public async Task Without_a_key_nothing_is_stored_and_the_key_is_ignored_on_get()
    {
        using var client = _factory.CreateClient();
        using var post = await client.SendAsync(Probe("tenant", "keyless"), Cancel);
        using var get = await client.SendAsync(WithKey(Request(HttpMethod.Get, "/v1/test/json"), "key-get"), Cancel);

        Assert.Equal(HttpStatusCode.Created, post.StatusCode);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal(0L, (await ProbeDatabase.CountAsync(postgres.SuperuserFor(_owner), _project, Cancel)).Keys);
    }

    [Theory]
    [InlineData("one, two")]
    [InlineData("has space")]
    [InlineData("é")]
    public async Task A_bad_key_answers_idempotency_key_invalid(string key)
    {
        using var client = _factory.CreateClient();
        using var request = Probe("tenant", "badkey");
        foreach (var value in key.Split(", "))
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", value);
        }

        using var response = await client.SendAsync(request, Cancel);

        await ProblemAsync(response, HttpStatusCode.BadRequest, "idempotency.key_invalid");
        Assert.Equal(0, Counters["tenant"]);
    }

    [Fact]
    public async Task A_key_longer_than_255_characters_is_refused()
    {
        using var client = _factory.CreateClient();
        using var response = await client.SendAsync(Probe("tenant", "long", key: new string('k', 256)), Cancel);

        await ProblemAsync(response, HttpStatusCode.BadRequest, "idempotency.key_invalid");
    }

    // ---- AC-12: conflicts -------------------------------------------------------------------------------------

    [Fact]
    public async Task The_same_key_with_a_different_body_answers_422()
    {
        using var client = _factory.CreateClient();
        using var first = await client.SendAsync(Probe("tenant", "first", key: "key-reuse"), Cancel);
        using var second = await client.SendAsync(Probe("tenant", "second", key: "key-reuse"), Cancel);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        await ProblemAsync(second, (HttpStatusCode)422, "idempotency.key_reused");
    }

    [Fact]
    public async Task The_same_key_while_the_first_request_runs_answers_409_with_retry_after()
    {
        using var client = _factory.CreateClient();
        var hold = Gate.HoldNext();
        var first = client.SendAsync(Probe("tenant", "slow", key: "key-busy"), Cancel);
        await hold.Entered.Task.WaitAsync(Cancel);

        using var second = await client.SendAsync(Probe("tenant", "slow", key: "key-busy"), Cancel);
        hold.Released.SetResult();
        using var firstResponse = await first;

        await ProblemAsync(second, HttpStatusCode.Conflict, "idempotency.in_progress");
        Assert.Equal("1", second.Headers.GetValues("Retry-After").Single());
        Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);
    }

    [Fact]
    public async Task A_failed_request_frees_its_key_for_a_corrected_one()
    {
        using var client = _factory.CreateClient();
        using var bad = await client.SendAsync(Probe("tenant", new string('n', 41), key: "key-fix"), Cancel);
        await ProblemAsync(bad, HttpStatusCode.BadRequest, "request.validation_failed");

        using var good = await client.SendAsync(Probe("tenant", new string('n', 40), key: "key-fix"), Cancel);

        Assert.Equal(HttpStatusCode.Created, good.StatusCode);
    }

    [Fact]
    public async Task Two_callers_with_one_key_text_each_get_their_own_result()
    {
        using var client = _factory.CreateClient();
        var other = NewAccount();
        using var mine = await client.SendAsync(Probe("tenant", "mine", key: "key-shared"), Cancel);
        using var theirs = await client.SendAsync(Probe("tenant", "theirs", key: "key-shared", actor: other), Cancel);
        using var anonymousOne = await client.SendAsync(Probe("anon", "anon-one", key: "key-shared", actor: null, peer: "203.0.113.1"), Cancel);
        using var anonymousTwo = await client.SendAsync(Probe("anon", "anon-two", key: "key-shared", actor: null, peer: "203.0.113.2"), Cancel);

        Assert.All([mine, theirs, anonymousOne, anonymousTwo], r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        Assert.Equal(2, Counters["tenant"]);
        Assert.Equal(2, Counters["anon"]);
    }

    // ---- AC-13: never twice -----------------------------------------------------------------------------------

    [Fact]
    public async Task A_crash_after_the_commit_and_before_the_save_answers_response_unavailable_and_never_runs_again()
    {
        using var client = _factory.CreateClient();
        _faults.SkipNext = true;
        using var first = await client.SendAsync(Probe("tenant", "crashed", key: "key-crash"), Cancel);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal("committed", await ScalarAsync<string>(_owner, "SELECT state FROM core.idempotency_keys", Cancel));

        using var retry = await client.SendAsync(Probe("tenant", "crashed", key: "key-crash"), Cancel);

        var body = await ProblemAsync(retry, HttpStatusCode.Conflict, "idempotency.response_unavailable");
        Assert.Equal("Read the resource to see the result. Do not send the change again with a new key.", body.GetProperty("hint").GetString());
        Assert.Equal(1, Counters["tenant"]);
        Assert.Equal(1L, (await ProbeDatabase.CountAsync(postgres.SuperuserFor(_owner), _project, Cancel)).Project);
    }

    [Fact]
    public async Task A_crash_before_the_commit_leaves_a_claim_that_goes_stale_and_then_runs()
    {
        using var client = _factory.CreateClient();
        _faults.SkipNext = true;
        using var first = await client.SendAsync(Probe("tenant", new string('x', 41), key: "key-stale"), Cancel);
        Assert.Equal(HttpStatusCode.BadRequest, first.StatusCode);
        Assert.Equal("started", await ScalarAsync<string>(_owner, "SELECT state FROM core.idempotency_keys", Cancel));

        using var tooSoon = await client.SendAsync(Probe("tenant", new string('x', 41), key: "key-stale"), Cancel);
        await ProblemAsync(tooSoon, HttpStatusCode.Conflict, "idempotency.in_progress");

        _clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        using var later = await client.SendAsync(Probe("tenant", new string('x', 41), key: "key-stale"), Cancel);

        await ProblemAsync(later, HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(0L, await ScalarAsync<long>(_owner, "SELECT count(*) FROM core.idempotency_keys", Cancel));
    }

    [Fact]
    public async Task A_slow_request_whose_claim_was_taken_over_cannot_commit()
    {
        using var client = _factory.CreateClient();
        var hold = Gate.HoldNext();
        var slow = client.SendAsync(Probe("tenant", "contested", key: "key-takeover"), Cancel);
        await hold.Entered.Task.WaitAsync(Cancel);

        _clock.Advance(TimeSpan.FromMinutes(2));
        using var takeover = await client.SendAsync(Probe("tenant", "contested", key: "key-takeover"), Cancel);
        hold.Released.SetResult();
        using var slowResponse = await slow;

        Assert.Equal(HttpStatusCode.Created, takeover.StatusCode);
        await ProblemAsync(slowResponse, HttpStatusCode.Conflict, "idempotency.in_progress");
        Assert.Equal(1L, (await ProbeDatabase.CountAsync(postgres.SuperuserFor(_owner), _project, Cancel)).Project);
        Assert.Equal(1L, (await ProbeDatabase.CountAsync(postgres.SuperuserFor(_owner), _project, Cancel)).Outbox);
    }

    // ---- AC-14: withheld bodies -------------------------------------------------------------------------------

    [Fact]
    public async Task A_secret_response_is_never_stored_and_its_retry_says_why()
    {
        using var client = _factory.CreateClient();
        using var first = await client.SendAsync(WithKey(Request(HttpMethod.Post, "/v1/test/secret", actor: _caller), "key-secret"), Cancel);
        Assert.Contains("TOPSECRET", await first.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);

        using var retry = await client.SendAsync(WithKey(Request(HttpMethod.Post, "/v1/test/secret", actor: _caller), "key-secret"), Cancel);

        var body = await ProblemAsync(retry, HttpStatusCode.Conflict, "idempotency.response_unavailable");
        Assert.Equal("The response held a secret that is shown only once. Create a new one if you lost it.", body.GetProperty("hint").GetString());
        Assert.Equal(1, Counters["secret"]);
        Assert.Equal(0L, await ScalarAsync<long>(_owner,
            "SELECT count(*) FROM core.idempotency_keys WHERE convert_from(coalesce(response_body, ''), 'UTF8') LIKE '%TOPSECRET%' OR response_headers::text LIKE '%TOPSECRET%'", Cancel));
        Assert.True(await ScalarAsync<bool>(_owner, "SELECT body_withheld AND response_body IS NULL FROM core.idempotency_keys", Cancel));
    }

    [Fact]
    public async Task Two_people_at_one_address_never_meet_through_an_anonymous_key()
    {
        using var client = _factory.CreateClient();
        using var mine = await client.SendAsync(Probe("anon", "mine", key: "key-1", actor: null, peer: "203.0.113.3"), Cancel);
        using var theirs = await client.SendAsync(Probe("anon", "theirs", key: "key-1", actor: null, peer: "203.0.113.3"), Cancel);

        // Spec 0101, AC-9: the second request runs as its own instead of learning that the key was used.
        Assert.Equal(HttpStatusCode.Created, mine.StatusCode);
        Assert.Equal(HttpStatusCode.Created, theirs.StatusCode);
        Assert.Equal(2, Counters["anon"]);
    }

    [Fact]
    public async Task An_anonymous_callers_body_is_never_stored()
    {
        using var client = _factory.CreateClient();
        using var first = await client.SendAsync(Probe("anon", "anonymous", key: "key-anon", actor: null), Cancel);
        using var retry = await client.SendAsync(Probe("anon", "anonymous", key: "key-anon", actor: null), Cancel);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        await ProblemAsync(retry, HttpStatusCode.Conflict, "idempotency.response_unavailable");
        Assert.Equal(1, Counters["anon"]);
    }

    [Fact]
    public async Task A_body_over_the_cap_is_not_stored()
    {
        using var client = _factory.CreateClient();
        using var first = await client.SendAsync(WithKey(Request(HttpMethod.Post, "/v1/test/big", actor: _caller), "key-big"), Cancel);
        using var retry = await client.SendAsync(WithKey(Request(HttpMethod.Post, "/v1/test/big", actor: _caller), "key-big"), Cancel);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.True((await first.Content.ReadAsByteArrayAsync(Cancel)).Length > 1024);
        await ProblemAsync(retry, HttpStatusCode.Conflict, "idempotency.response_unavailable");
        Assert.Equal(1, Counters["big"]);
    }

    // ---- AC-15: expiry ----------------------------------------------------------------------------------------

    [Fact]
    public async Task After_24_hours_a_key_counts_as_new_and_the_sweep_removes_expired_rows()
    {
        using var client = _factory.CreateClient();
        using var old = await client.SendAsync(Probe("tenant", "day-one", key: "key-old"), Cancel);
        _clock.Advance(TimeSpan.FromHours(12));
        using var newer = await client.SendAsync(Probe("tenant", "day-one-later", key: "key-newer"), Cancel);
        _clock.Advance(TimeSpan.FromHours(12) + TimeSpan.FromSeconds(1));

        using var again = await client.SendAsync(Probe("tenant", "day-two", key: "key-old"), Cancel);
        Assert.Equal(HttpStatusCode.Created, again.StatusCode);
        Assert.False(again.Headers.Contains("Idempotency-Replayed"));

        _clock.Advance(TimeSpan.FromHours(13));
        var sweep = _factory.Services.GetServices<IHostedService>().OfType<IdempotencySweepService>().Single();
        await sweep.SweepOnceAsync(Cancel);

        Assert.Equal(["key-old"], await ColumnAsync(_owner, "SELECT key FROM core.idempotency_keys", Cancel));
    }

    // ---- AC-16, AC-17: dry runs -------------------------------------------------------------------------------

    [Theory]
    [InlineData("tenant")]
    [InlineData("ef")]
    public async Task A_dry_run_answers_the_envelope_and_leaves_nothing_behind(string probe)
    {
        using var client = _factory.CreateClient();
        using var request = DryRun(Probe(probe, "dry", key: "key-dry"));

        using var response = await client.SendAsync(request, Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("true", response.Headers.GetValues("Orvano-Dry-Run").Single());
        Assert.Null(response.Headers.Location);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        var root = json.RootElement;
        Assert.True(root.GetProperty("dry_run").GetBoolean());
        Assert.Equal(201, root.GetProperty("status").GetInt32());
        Assert.Equal("dry", root.GetProperty("result").GetProperty("name").GetString());
        var evt = Assert.Single(root.GetProperty("effects").GetProperty("events").EnumerateArray());
        Assert.Equal("probe.created", evt.GetProperty("type").GetString());
        Assert.Equal("dry", evt.GetProperty("payload").GetProperty("name").GetString());
        Assert.Empty(root.GetProperty("effects").GetProperty("sql").EnumerateArray());
        Assert.Empty(root.GetProperty("effects").GetProperty("files").EnumerateArray());

        Assert.Equal((0L, 0L, 0L, 0L, 0L), await ProbeDatabase.CountAsync(postgres.SuperuserFor(_owner), _project, Cancel));
    }

    [Fact]
    public async Task A_dry_run_that_breaks_a_unique_constraint_answers_the_same_problem_as_the_real_call()
    {
        using var client = _factory.CreateClient();
        using var real = await client.SendAsync(Probe("tenant", "taken"), Cancel);
        Assert.Equal(HttpStatusCode.Created, real.StatusCode);

        using var realAgain = await client.SendAsync(Probe("tenant", "taken"), Cancel);
        using var dry = await client.SendAsync(DryRun(Probe("tenant", "taken")), Cancel);

        await ProblemAsync(realAgain, HttpStatusCode.Conflict, "probe.name_taken");
        await ProblemAsync(dry, HttpStatusCode.Conflict, "probe.name_taken");
        Assert.Equal("true", dry.Headers.GetValues("Orvano-Dry-Run").Single());
    }

    [Fact]
    public async Task A_dry_run_header_that_is_not_true_or_false_is_refused_and_ignored_on_get()
    {
        using var client = _factory.CreateClient();
        using var maybe = Probe("tenant", "maybe");
        maybe.Headers.Add("Orvano-Dry-Run", "maybe");
        using var get = Request(HttpMethod.Get, "/v1/test/json");
        get.Headers.Add("Orvano-Dry-Run", "maybe");
        using var off = Probe("tenant", "off");
        off.Headers.Add("Orvano-Dry-Run", "FALSE");

        using var refused = await client.SendAsync(maybe, Cancel);
        using var ignored = await client.SendAsync(get, Cancel);
        using var normal = await client.SendAsync(off, Cancel);

        await ProblemAsync(refused, HttpStatusCode.BadRequest, "dry_run.invalid");
        Assert.Equal(HttpStatusCode.OK, ignored.StatusCode);
        Assert.False(ignored.Headers.Contains("Orvano-Dry-Run"));
        Assert.Equal(HttpStatusCode.Created, normal.StatusCode);
    }

    [Fact]
    public async Task A_raw_commit_during_a_dry_run_is_refused_by_postgres()
    {
        using var client = _factory.CreateClient();
        using var response = await client.SendAsync(DryRun(Probe("raw_commit", "sneaky")), Cancel);

        await ProblemAsync(response, HttpStatusCode.InternalServerError, "internal.error");
        Assert.Contains(_factory.Logs.Entries, e => e.Level == LogLevel.Critical && e.Message == "A dry run tried to commit.");
        Assert.Equal(0L, (await ProbeDatabase.CountAsync(postgres.SuperuserFor(_owner), _project, Cancel)).Outbox);
    }

    [Fact]
    public async Task A_raw_commit_outside_a_dry_run_is_not_affected_by_the_backstop()
    {
        using var client = _factory.CreateClient();
        using var response = await client.SendAsync(Probe("raw_commit", "plain"), Cancel);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(1L, (await ProbeDatabase.CountAsync(postgres.SuperuserFor(_owner), _project, Cancel)).Outbox);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------

    private HttpRequestMessage Probe(string kind, string name, string? key = null, string? peer = null) =>
        Probe(kind, name, key, _caller, peer);

    private HttpRequestMessage Probe(string kind, string name, string? key, Actor? actor, string? peer = null)
    {
        var request = Request(HttpMethod.Post, $"/v1/test/probes/{kind}", new { name }, actor, actor is null ? null : _project, peer);
        return key is null ? request : WithKey(request, key);
    }

    private static HttpRequestMessage WithKey(HttpRequestMessage request, string key)
    {
        request.Headers.Add("Idempotency-Key", key);
        return request;
    }

    private static HttpRequestMessage DryRun(HttpRequestMessage request)
    {
        request.Headers.Add("Orvano-Dry-Run", "true");
        return request;
    }

    private async Task SeedRowsAsync(string filter, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await ExecuteAsync(_owner, $"INSERT INTO {ProbeDatabase.Schema}.rows (id, filter) VALUES ($1, $2)", Cancel, Guid.CreateVersion7(), filter);
        }
    }
}
