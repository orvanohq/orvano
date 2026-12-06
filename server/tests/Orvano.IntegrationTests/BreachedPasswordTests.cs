using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.BreachTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The breached password check on every new password, failing open (spec 0018, AC-3, AC-4).</summary>
public sealed class BreachedPasswordTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Breached = "password123456";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sign_up_sends_only_the_hash_prefix_with_padding_and_refuses_a_listed_password()
    {
        var range = new FakeRangeHandler { Answer = (_, _) => Task.FromResult(FakeRangeHandler.Listing(Breached, 3_861_493)) };
        var (host, owner, admin) = await StartAsync(range);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email = "ada@example.com", password = Breached }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");

        var error = problem.GetProperty("errors").EnumerateArray().Single();
        Assert.Equal(("password", "breached"), (error.GetProperty("field").GetString(), error.GetProperty("code").GetString()));
        Assert.DoesNotContain("3861493", problem.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("3,861,493", problem.GetRawText(), StringComparison.Ordinal);
        var request = Assert.Single(range.Requests);
        var sha1 = FakeRangeHandler.Sha1Of(Breached);
        Assert.Equal($"https://api.pwnedpasswords.com/range/{sha1[..5]}", request.Uri.AbsoluteUri);
        Assert.Equal("true", request.Padding);
        Assert.Equal("Orvano", request.UserAgent);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));

        // The prefix and the rest of the hash appear in no log line.
        Assert.DoesNotContain(sha1[..5], host.Logs.AllText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(sha1[5..], host.Logs.AllText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_password_on_a_padding_row_or_not_listed_is_accepted()
    {
        var range = new FakeRangeHandler { Answer = (_, _) => Task.FromResult(FakeRangeHandler.Range((FakeRangeHandler.Sha1Of(UserPassword)[5..].ToLowerInvariant(), 0))) };
        var (host, _, admin) = await StartAsync(range);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        await client.SignUpAsync(project, "ada@example.com", Cancel);
        range.Answer = (_, _) => Task.FromResult(FakeRangeHandler.Range());
        await client.SignUpAsync(project, "grace@example.com", Cancel, "a different good password");
        Assert.Equal(2, range.Requests.Count);
    }

    [Fact]
    public async Task A_listed_suffix_matches_in_any_case()
    {
        var range = new FakeRangeHandler { Answer = (_, _) => Task.FromResult(FakeRangeHandler.Range((FakeRangeHandler.Sha1Of(Breached)[5..].ToLowerInvariant(), 1))) };
        var (host, _, admin) = await StartAsync(range);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email = "ada@example.com", password = Breached }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
    }

    public static TheoryData<string> Failures => ["timeout", "refused", "status", "redirect", "huge", "garbage"];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task When_the_range_api_cannot_answer_the_password_is_accepted_with_a_warning(string failure)
    {
        var range = new FakeRangeHandler();
        var (host, owner, admin) = await StartAsync(range, more: new Dictionary<string, string> { ["Auth:BreachedPasswords:Timeout"] = "00:00:00.5" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        range.Answer = FailWith(failure);

        await client.SignUpAsync(project, "ada@example.com", Cancel, Breached);

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
        var warning = Assert.Single(host.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("breached password check", StringComparison.Ordinal));
        Assert.Contains("api.pwnedpasswords.com", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeRangeHandler.Sha1Of(Breached)[..5], host.Logs.AllText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Five_unavailable_checks_in_a_row_skip_the_call_for_60_seconds_with_one_warning_a_minute()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var range = new FakeRangeHandler();
        var (host, _, admin) = await StartAsync(range, clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        range.Answer = FailWith("status");

        for (var i = 0; i < 7; i++)
        {
            await client.SignUpAsync(project, $"user{i}@example.com", Cancel);
        }

        // Five calls opened the breaker; the next two made none. One warning for all of them.
        Assert.Equal(5, range.Requests.Count);
        Assert.Single(host.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("breached password check", StringComparison.Ordinal));

        clock.Advance(TimeSpan.FromSeconds(61));
        range.Answer = (_, _) => Task.FromResult(FakeRangeHandler.Range());
        await client.SignUpAsync(project, "after@example.com", Cancel);
        Assert.Equal(6, range.Requests.Count);

        // A clean answer closed the breaker: the next failures count from zero, and the next warning waits a minute.
        range.Answer = FailWith("status");
        await client.SignUpAsync(project, "again@example.com", Cancel);
        Assert.Equal(7, range.Requests.Count);
        Assert.Equal(2, host.Logs.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("breached password check", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task With_the_check_off_nothing_is_sent()
    {
        var range = new FakeRangeHandler { Answer = (_, _) => Task.FromResult(FakeRangeHandler.Listing(Breached)) };
        var (host, _, admin) = await StartAsync(range, settings: new Dictionary<string, string>());
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        await client.SignUpAsync(project, "ada@example.com", Cancel, Breached);

        Assert.Empty(range.Requests);
    }

    [Fact]
    public async Task A_mirror_url_is_used_instead_of_the_public_api()
    {
        var range = new FakeRangeHandler();
        var (host, _, admin) = await StartAsync(range, more: new Dictionary<string, string> { ["Auth:BreachedPasswords:RangeUrl"] = "http://mirror.internal:8080/pwned/range/" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        await client.SignUpAsync(project, "ada@example.com", Cancel);

        Assert.Equal($"http://mirror.internal:8080/pwned/range/{FakeRangeHandler.Sha1Of(UserPassword)[..5]}", Assert.Single(range.Requests).Uri.AbsoluteUri);
    }

    [Fact]
    public async Task Console_passwords_take_the_check_too_the_claim_the_account_change_and_the_host_reset()
    {
        var range = new FakeRangeHandler { Answer = (_, _) => Task.FromResult(FakeRangeHandler.Listing(Breached + Breached)) };
        var owner = await postgres.CreateDatabaseAsync();
        var factory = await PipelineTestHost.Create(owner, settings: Settings(On()), consumers: false, configure: services => services.UseFakeRange(range)).StartAsync(Cancel);
        await using var _f = factory;
        using var client = factory.Client();

        var claim = await client.PostAsJsonAsync("/v1/setup/claim", ClaimBody(password: Breached + Breached), Cancel);
        var problem = await ApiTestHost.ProblemAsync(claim, HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("breached", problem.GetProperty("errors").EnumerateArray().Single(e => e.GetProperty("field").GetString() == "password").GetProperty("code").GetString());

        var session = await factory.ClaimAsync(Cancel);
        var change = await client.SendAsync(Request(HttpMethod.Patch, "/v1/account", session, new { current_password = Password, new_password = Breached + Breached }), Cancel);
        problem = await ApiTestHost.ProblemAsync(change, HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("breached", problem.GetProperty("errors").EnumerateArray().Single().GetProperty("code").GetString());

        var (code, _, error) = await RunAccountCommandAsync(owner, ["account", "reset-password", "--email", Email, "--password-stdin"], Breached + Breached,
            On(), services => services.UseFakeRange(range));
        Assert.Equal(2, code);
        Assert.Contains("known data breach", error, StringComparison.Ordinal);
        Assert.Equal(3, range.Requests.Count(r => r.Uri.AbsolutePath.EndsWith(FakeRangeHandler.Sha1Of(Breached + Breached)[..5], StringComparison.Ordinal)));
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> FailWith(string failure) => failure switch
    {
        "timeout" => async (_, cancellationToken) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return FakeRangeHandler.Range();
        }
        ,
        "refused" => (_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused"),
        "status" => (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
        "redirect" => (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://example.com/elsewhere") } }),
        "huge" => (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('A', 1024 * 1024 + 1)) }),
        "garbage" => (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>not a range</html>") }),
        _ => throw new ArgumentOutOfRangeException(nameof(failure)),
    };

    // The admin's claim during setup checks its password too; each test counts only its own requests.
    private async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(FakeRangeHandler range, ManualClock? clock = null,
        IReadOnlyDictionary<string, string>? more = null, IReadOnlyDictionary<string, string>? settings = null)
    {
        var started = await ProjectTestSupport.StartAsync(postgres, Cancel, settings ?? On(more), services =>
        {
            KeyProbes.Register(services);
            services.UseFakeRange(range);
            if (clock is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            }
        });
        range.Requests.Clear();
        return started;
    }
}
