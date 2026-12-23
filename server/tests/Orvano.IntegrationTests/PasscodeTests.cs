using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Six digit sign in codes: the send, the stored keyed hash, the sign in, wrong tries and their limit (spec 0021, AC-6 to AC-8).</summary>
public sealed class PasscodeTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_code_is_stored_only_as_its_keyed_hash_and_signs_in_typed_with_spaces_or_hyphens()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();

        using var sent = await client.SendAsync(SendPasscode(project, email), Cancel);
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
        var code = await host.CodeToAsync(mailpit.Mailpit, email, Cancel);

        var stored = await ScalarAsync<byte[]>(owner, "SELECT token_hash FROM auth.sign_in_tokens WHERE kind = 'passcode' AND expires_at = created_at + interval '10 minutes'", Cancel);
        Assert.NotNull(stored);
        Assert.NotEqual(Sha256(code), stored);
        Assert.Equal(KeyedHashOf(host, project, email, code), stored);
        Assert.Equal(["anonymous|email"], await ColumnAsync(owner, "SELECT actor_type || '|' || target_type FROM core.audit_events WHERE action = 'passcode.requested'", Cancel));

        var typed = code[..3] + " - " + code[3..];
        var tokens = await AuthTestSupport.JsonAsync(await client.SendAsync(PasscodeSignIn(project, " " + email.ToUpperInvariant(), " " + typed + " "), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Equal("passcode", tokens.GetProperty("session").GetProperty("sign_in_method").GetString());
        Assert.True(tokens.GetProperty("user").GetProperty("email_verified").GetBoolean());
        Assert.Equal(["passcode"], await ColumnAsync(owner, "SELECT payload->>'via' FROM core.outbox_events WHERE type = 'user.email_verified'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.sign_in_tokens", Cancel));

        // Used once.
        await ApiTestHost.ProblemAsync(await client.SendAsync(PasscodeSignIn(project, email, code), Cancel), HttpStatusCode.BadRequest, "auth.passcode_invalid");
    }

    [Fact]
    public async Task A_malformed_code_or_email_is_refused_with_no_read_and_no_count()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await client.SendAsync(SendPasscode(project, email), Cancel);
        var code = await host.CodeToAsync(mailpit.Mailpit, email, Cancel);

        foreach (var bad in new[] { "12345", "1234567", "12a456", "１２３４５６", "12_456", "12 34 5" })
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(PasscodeSignIn(project, email, bad), Cancel), HttpStatusCode.BadRequest, "auth.passcode_invalid");
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(PasscodeSignIn(project, "not an email", code), Cancel), HttpStatusCode.BadRequest, "auth.passcode_invalid");
        Assert.Equal(0, await ScalarAsync<int>(owner, "SELECT failed_attempts FROM auth.sign_in_tokens", Cancel));
        await client.SignInWithPasscodeAsync(project, email, code, Cancel);
    }

    [Fact]
    public async Task A_wrong_expired_used_missing_or_other_projects_code_gives_one_body()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, _, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (other, _) = await client.LinkProjectAsync(admin, null, Cancel, "Other");
        var email = NewEmail();
        await client.SendAsync(SendPasscode(project, email), Cancel);
        var code = await host.CodeToAsync(mailpit.Mailpit, email, Cancel);
        var wrong = code == "000000" ? "000001" : "000000";

        var bodies = new List<string>
        {
            await BodyAsync(await client.SendAsync(PasscodeSignIn(project, email, wrong), Cancel)),
            await BodyAsync(await client.SendAsync(PasscodeSignIn(project, NewEmail(), code), Cancel)),
            await BodyAsync(await client.SendAsync(PasscodeSignIn(other, email, code), Cancel)),
        };

        clock.Advance(TimeSpan.FromMinutes(10));
        bodies.Add(await BodyAsync(await client.SendAsync(PasscodeSignIn(project, email, code), Cancel)));
        Assert.Single(bodies.Distinct(StringComparer.Ordinal));

        clock.Advance(TimeSpan.FromMinutes(1));
        await client.SendAsync(SendPasscode(project, email), Cancel);
        var fresh = await host.CodeToAsync(mailpit.Mailpit, email, Cancel, count: 2);
        await client.SignInWithPasscodeAsync(project, email, fresh, Cancel);
        Assert.Equal(bodies[0], await BodyAsync(await client.SendAsync(PasscodeSignIn(project, email, fresh), Cancel)));
    }

    [Fact]
    public async Task The_right_code_is_refused_like_a_wrong_one_once_the_address_is_over_its_limit()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, _, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await client.SendAsync(SendPasscode(project, email), Cancel);
        var code = await host.CodeToAsync(mailpit.Mailpit, email, Cancel);

        // Spec 0101, AC-1: a passcode is never remembered as a known credential, or a full limit would point out the right guess.
        for (var i = 0; i < Orvano.Infrastructure.Api.Access.RejectionLimiter.MaxRejectedPerWindow; i++)
        {
            (await client.SendAsync(Refresh(project, "orr_" + new string('0', 46) + i.ToString("00", System.Globalization.CultureInfo.InvariantCulture)), Cancel)).Dispose();
        }

        using var right = await client.SendAsync(PasscodeSignIn(project, email, code), Cancel);
        Assert.Equal(HttpStatusCode.TooManyRequests, right.StatusCode);
    }

    [Fact]
    public async Task The_fifth_wrong_try_ends_the_code_which_still_holds_back_a_new_send_for_the_minute()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await client.SendAsync(SendPasscode(project, email), Cancel);
        var code = await host.CodeToAsync(mailpit.Mailpit, email, Cancel);
        var wrong = code == "000000" ? "000001" : "000000";

        for (var i = 1; i <= 5; i++)
        {
            // A wrong try in a dry run counts too: the check transaction is not the dry run's.
            var request = PasscodeSignIn(project, email, wrong);
            if (i == 3)
            {
                request.Headers.Add("Orvano-Dry-Run", "true");
            }

            await ApiTestHost.ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.BadRequest, "auth.passcode_invalid");
            Assert.Equal(i, await ScalarAsync<int>(owner, "SELECT failed_attempts FROM auth.sign_in_tokens", Cancel));
        }

        Assert.Contains("ended by its fifth wrong try", host.Logs.AllText, StringComparison.Ordinal);
        await ApiTestHost.ProblemAsync(await client.SendAsync(PasscodeSignIn(project, email, code), Cancel), HttpStatusCode.BadRequest, "auth.passcode_invalid");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.sign_in_tokens", Cancel));

        clock.Advance(TimeSpan.FromSeconds(30));
        using var early = await client.SendAsync(SendPasscode(project, email), Cancel);
        Assert.Equal(HttpStatusCode.Accepted, early.StatusCode);
        Assert.Equal("30", early.Headers.GetValues("Retry-After").Single());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'passcode.requested'", Cancel));

        clock.Advance(TimeSpan.FromSeconds(31));
        await client.SendAsync(SendPasscode(project, email), Cancel);
        var fresh = await host.CodeToAsync(mailpit.Mailpit, email, Cancel, count: 2);
        Assert.Equal(0, await ScalarAsync<int>(owner, "SELECT failed_attempts FROM auth.sign_in_tokens", Cancel));
        Assert.Equal(KeyedHashOf(host, project, email, fresh), await ScalarAsync<byte[]>(owner, "SELECT token_hash FROM auth.sign_in_tokens", Cancel));
        await client.SignInWithPasscodeAsync(project, email, fresh, Cancel);
    }

    [Fact]
    public async Task Twenty_parallel_wrong_tries_count_at_most_five_and_all_fail()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await client.SendAsync(SendPasscode(project, email), Cancel);
        var code = await host.CodeToAsync(mailpit.Mailpit, email, Cancel);
        var wrong = code == "000000" ? "000001" : "000000";

        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => client.SendAsync(PasscodeSignIn(project, email, wrong, peer: $"198.51.100.{i + 1}"), Cancel)));

        Assert.All(answers, a => Assert.Equal(HttpStatusCode.BadRequest, a.StatusCode));
        Assert.Equal(5, await ScalarAsync<int>(owner, "SELECT failed_attempts FROM auth.sign_in_tokens", Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(PasscodeSignIn(project, email, code), Cancel), HttpStatusCode.BadRequest, "auth.passcode_invalid");
    }

    [Fact]
    public async Task Two_parallel_first_sends_store_one_code_and_queue_one_email()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();

        var answers = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => client.SendAsync(SendPasscode(project, email), Cancel)));

        Assert.All(answers, a => Assert.Equal(HttpStatusCode.Accepted, a.StatusCode));
        Assert.Single(answers, a => a.Headers.Contains("Retry-After"));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.sign_in_tokens", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'email.send_auth'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'passcode.requested'", Cancel));
    }

    [Fact]
    public async Task A_passcode_sign_in_voids_the_pending_link_and_wrong_codes_count_in_the_address_limiter()
    {
        var (host, _, admin) = await StartAsync(configure: services => RejectionLimits.Pin(services, new ManualClock()));
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        await client.SendAsync(SendMagicLink(project, email), Cancel);
        var link = await host.LinkToAsync(mailpit.Mailpit, email, Cancel);
        await client.SendAsync(SendPasscode(project, email), Cancel);
        var code = await host.CodeToAsync(mailpit.Mailpit, email, Cancel, count: 2);

        await client.SignInWithPasscodeAsync(project, email, code, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(MagicLinkSignIn(project, TokenOf(link)), Cancel), HttpStatusCode.BadRequest, "auth.email_token_invalid");

        const string Peer = "203.0.113.79";
        for (var i = 0; i < 60; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(PasscodeSignIn(project, NewEmail(), "123456", Peer), Cancel), HttpStatusCode.BadRequest, "auth.passcode_invalid");
        }

        using var limited = await client.SendAsync(PasscodeSignIn(project, NewEmail(), "123456", Peer), Cancel);
        await ApiTestHost.ProblemAsync(limited, HttpStatusCode.TooManyRequests, "auth.token_lookups_limited");
    }

    // The keyed hash the server stores: the project's 16 bytes, the email, a zero byte and the code.
    private static byte[] KeyedHashOf(OrvanoAppFactory host, string project, string email, string code)
    {
        var id = ProjectId.Parse(project, null).Value;
        var data = new List<byte>(id.ToByteArray(bigEndian: true));
        data.AddRange(Encoding.UTF8.GetBytes(email.ToLowerInvariant()));
        data.Add(0);
        data.AddRange(Encoding.ASCII.GetBytes(code));
        return host.Services.GetRequiredService<IKeyedHash>().Compute("auth.passcode", data.ToArray());
    }

    // A problem body without the fields that differ per request.
    private static async Task<string> BodyAsync(HttpResponseMessage response)
    {
        var problem = await ApiTestHost.ProblemAsync(response, HttpStatusCode.BadRequest, "auth.passcode_invalid");
        return string.Join("|", problem.EnumerateObject().Where(p => p.Name is not ("instance" or "request_id" or "trace_id")).Select(p => p.Name + "=" + p.Value.GetRawText()));
    }

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(ManualClock? clock = null, Action<IServiceCollection>? configure = null) =>
        ProjectTestSupport.StartAsync(postgres, Cancel, null, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            if (clock is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            }

            configure?.Invoke(services);
        });
}
