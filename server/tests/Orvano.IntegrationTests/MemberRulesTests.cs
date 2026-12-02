using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Modules.Auth.Passwords;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The rest of spec 0011's contract that the feature suites leave open: dry runs and safe retries of member changes
/// (AC-13), where each value comes from (Value sourcing), the invite lifetime setting, and the hash limit on accept (AC-7).
/// </summary>
public sealed class MemberRulesTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-13

    [Fact]
    public async Task A_dry_run_role_change_and_removal_change_nothing_and_write_no_event()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var grace = await host.SecondMemberAsync(admin, "developer", Cancel);
        var auditsBefore = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events", Cancel);

        using var change = Request(HttpMethod.Patch, $"/v1/members/{grace}", admin, new { role = "viewer" });
        change.Headers.Add("Orvano-Dry-Run", "true");
        var changed = await JsonAsync(await client.SendAsync(change, Cancel), HttpStatusCode.OK, Cancel);
        using var remove = Request(HttpMethod.Delete, $"/v1/members/{grace}", admin);
        remove.Headers.Add("Orvano-Dry-Run", "true");
        var removed = await JsonAsync(await client.SendAsync(remove, Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal(200, changed.GetProperty("status").GetInt32());
        Assert.Equal("viewer", changed.GetProperty("result").GetProperty("role").GetString());
        Assert.Equal(["member.role_changed"], changed.GetProperty("effects").GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()));
        Assert.Equal(204, removed.GetProperty("status").GetInt32());
        Assert.Equal(["developer"], await ColumnAsync(owner, "SELECT role FROM projects.members WHERE id = $1", Cancel, Orvano.Wire.Ids.MemberId.Parse(grace, null).Value));
        Assert.Equal(auditsBefore, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type LIKE 'member.r%'", Cancel));
    }

    [Fact]
    public async Task A_role_change_sent_twice_with_one_key_changes_once_and_replays_the_answer()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var grace = await host.SecondMemberAsync(admin, "developer", Cancel);
        var key = Guid.NewGuid().ToString();

        HttpRequestMessage Send()
        {
            var request = Request(HttpMethod.Patch, $"/v1/members/{grace}", admin, new { role = "viewer" });
            request.Headers.Add("Idempotency-Key", key);
            return request;
        }

        using var first = await client.SendAsync(Send(), Cancel);
        await ExecuteAsync(owner, "UPDATE projects.members SET role = 'developer' WHERE id = $1", Cancel, Orvano.Wire.Ids.MemberId.Parse(grace, null).Value);
        using var second = await client.SendAsync(Send(), Cancel);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal(await first.Content.ReadAsStringAsync(Cancel), await second.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'member.role_changed'", Cancel));
        Assert.Equal(["developer"], await ColumnAsync(owner, "SELECT role FROM projects.members WHERE id = $1", Cancel, Orvano.Wire.Ids.MemberId.Parse(grace, null).Value));
    }

    [Fact]
    public async Task An_invite_sent_again_with_its_key_never_replays_the_token()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var key = Guid.NewGuid().ToString();

        HttpRequestMessage Send()
        {
            var request = Request(HttpMethod.Post, "/v1/invitations", admin, new { email = "grace@orvano.example.com", role = "viewer" });
            request.Headers.Add("Idempotency-Key", key);
            return request;
        }

        var created = await JsonAsync(await client.SendAsync(Send(), Cancel), HttpStatusCode.Created, Cancel);
        using var again = await client.SendAsync(Send(), Cancel);

        await ApiTestHost.ProblemAsync(again, HttpStatusCode.Conflict, "idempotency.response_unavailable");
        Assert.DoesNotContain(created.GetProperty("token").GetString()!, await again.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.invitations", Cancel));
    }

    // Value sourcing: the member's role is Auth's pending_role at the time the job runs, never the event's.

    [Fact]
    public async Task The_member_gets_the_pending_role_the_account_holds_when_the_job_runs()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var invitation = await client.InviteAsync(admin, "grace@orvano.example.com", "viewer", Cancel);
        var session = await client.AcceptAsync(invitation.Token, Cancel);

        await ExecuteAsync(owner, "UPDATE auth.accounts SET pending_role = 'developer' WHERE email_normalized = 'grace@orvano.example.com'", Cancel);
        await host.RunMemberPipelineAsync(Cancel);

        var read = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("developer", read.GetProperty("role").GetString());
        Assert.Equal(["viewer"], await ColumnAsync(owner, "SELECT payload->>'role' FROM core.events WHERE type = 'invitation.accepted'", Cancel));
    }

    // Value sourcing: accept_url takes the scheme and host the forwarded headers stage settled.

    [Fact]
    public async Task The_link_uses_the_scheme_a_trusted_proxy_forwarded_and_the_request_host()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        using var request = Request(HttpMethod.Post, "/v1/invitations", admin, new { email = "grace@orvano.example.com", role = "viewer" });
        request.Headers.Host = "orvano.example.com";
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-For", "203.0.113.7");
        request.Headers.Add(ApiTestHost.PeerHeader, "10.0.0.5");

        var body = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.Created, Cancel);

        Assert.Equal($"https://orvano.example.com/console/invite/#{body.GetProperty("token").GetString()}", body.GetProperty("accept_url").GetString());
    }

    [Fact]
    public async Task An_untrusted_peer_cannot_turn_the_link_into_https()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        using var request = Request(HttpMethod.Post, "/v1/invitations", admin, new { email = "grace@orvano.example.com", role = "viewer" });
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add(ApiTestHost.PeerHeader, "198.51.100.9");

        var body = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.Created, Cancel);

        Assert.StartsWith("http://localhost/console/invite/#", body.GetProperty("accept_url").GetString(), StringComparison.Ordinal);
    }

    // Value sourcing and configuration: expires_at is the clock plus Auth:Invitations:Lifetime.

    [Fact]
    public async Task An_invitation_lasts_the_configured_lifetime()
    {
        var (host, _, admin) = await StartAsync(new Dictionary<string, string> { ["Auth:Invitations:Lifetime"] = "01:00:00" });
        await using var _h = host;
        using var client = host.Client();

        var body = (await client.InviteAsync(admin, "grace@orvano.example.com", "viewer", Cancel)).Body;

        Assert.Equal(TimeSpan.FromHours(1), body.GetProperty("expires_at").GetDateTimeOffset() - body.GetProperty("created_at").GetDateTimeOffset());
    }

    [Theory]
    [InlineData("00:30:00")]
    [InlineData("31.00:00:00")]
    public async Task A_lifetime_outside_one_hour_to_thirty_days_stops_startup_and_names_the_setting(string lifetime)
    {
        await using var factory = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase, settings: new Dictionary<string, string> { ["Auth:Invitations:Lifetime"] = lifetime });

        var failure = factory.StartupValidationFailure()
            ?? throw new Xunit.Sdk.XunitException($"Expected startup to fail. Logged:{Environment.NewLine}{factory.Logs.AllText}");

        Assert.Contains("The setting Auth:Invitations:Lifetime must be between 01:00:00 and 30.00:00:00", failure.Message, StringComparison.Ordinal);
    }

    // covers: AC-7 (the hash limit of spec 0010 applies to accept)

    [Fact]
    public async Task With_every_hash_slot_busy_and_the_queue_full_accept_answers_auth_busy_and_makes_nothing()
    {
        using var hasher = new TestHasher();
        var (host, owner, admin) = await StartAsync(new Dictionary<string, string> { ["Auth:Password:MaxConcurrentHashes"] = "1" },
            services => services.Replace(ServiceDescriptor.Singleton<IPasswordHasher>(hasher)));
        await using var _h = host;
        using var client = host.Client();
        var tokens = new List<string>();
        for (var i = 0; i < 10; i++)
        {
            tokens.Add((await client.InviteAsync(admin, $"queued{i}@orvano.example.com", "viewer", Cancel)).Token);
        }

        hasher.Block();
        var held = tokens.Take(9).Select(async token =>
        {
            using var each = host.Client();
            using var response = await each.SendAsync(Accept(token), Cancel);
            return response.StatusCode;
        }).ToList();
        await PipelineTestHost.WaitUntilAsync(() => hasher.Inside == 1, TimeSpan.FromSeconds(10), "the first hash to start");
        await Task.Delay(200, Cancel);

        using var busy = await client.SendAsync(Accept(tokens[9]), Cancel);
        await ApiTestHost.ProblemAsync(busy, HttpStatusCode.ServiceUnavailable, "auth.busy");
        Assert.Equal("1", busy.Headers.GetValues("Retry-After").Single());
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.accounts WHERE email_normalized = 'queued9@orvano.example.com'", Cancel));

        hasher.Release();
        Assert.All(await Task.WhenAll(held), status => Assert.Equal(HttpStatusCode.Created, status));
    }

    // covers: AC-6 (the token rides in a header the preview requires)

    [Fact]
    public async Task A_preview_with_no_token_header_is_refused_as_an_invalid_request()
    {
        var (host, _, _) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();

        using var response = await client.SendAsync(ContractCheck.Skip(new HttpRequestMessage(HttpMethod.Get, "/v1/invitation")), Cancel);

        // A missing required header is a binding failure: the platform's request.invalid (spec 0006), before any lookup.
        await ApiTestHost.ProblemAsync(response, HttpStatusCode.BadRequest, "request.invalid");
    }

    private async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(IReadOnlyDictionary<string, string>? more = null, Action<IServiceCollection>? configure = null)
    {
        var owner = await postgres.CreateDatabaseAsync();
        var host = await PipelineTestHost.Create(owner, settings: Settings(more), consumers: false, configure: configure).StartAsync(Cancel);
        return (host, owner, await host.ClaimAsAdminAsync(Cancel));
    }
}
