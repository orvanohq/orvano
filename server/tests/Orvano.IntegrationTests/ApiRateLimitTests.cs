using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Wire;
using static Orvano.IntegrationTests.ApiTestHost;

namespace Orvano.IntegrationTests;

/// <summary>Rate limits per caller, in three tiers, with their headers (spec 0006, AC-18). Postgres is never contacted.</summary>
public sealed class ApiRateLimitTests : IAsyncDisposable
{
    private readonly ManualClock _clock = new();
    private readonly OrvanoAppFactory _factory;

    public ApiRateLimitTests()
    {
        _factory = Create(UnreachableDatabase, new Dictionary<string, string>
        {
            ["Api:RateLimits:Anonymous"] = "3",
            ["Api:RateLimits:User"] = "3",
            ["Api:RateLimits:Server"] = "5",
        }, services => services.AddSingleton<TimeProvider>(_clock));
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_fourth_request_in_a_window_answers_429_and_the_next_window_starts_again()
    {
        using var client = _factory.CreateClient();
        var remaining = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            using var ok = await client.SendAsync(Request(HttpMethod.Get, "/v1/test/json", peer: "203.0.113.50"), Cancel);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal("3", Header(ok, "RateLimit-Limit"));
            Assert.Equal("60", Header(ok, "RateLimit-Reset"));
            remaining.Add(Header(ok, "RateLimit-Remaining")!);
        }

        _clock.Advance(TimeSpan.FromSeconds(20));
        using var refused = await client.SendAsync(Request(HttpMethod.Get, "/v1/test/json", peer: "203.0.113.50"), Cancel);

        Assert.Equal(["2", "1", "0"], remaining);
        var body = await ProblemAsync(refused, HttpStatusCode.TooManyRequests, "rate_limit.exceeded");
        Assert.Equal("This caller may send 3 requests per 60 seconds.", body.GetProperty("detail").GetString());
        Assert.Equal("40", Header(refused, "Retry-After"));
        Assert.Equal("40", Header(refused, "RateLimit-Reset"));
        Assert.Equal("0", Header(refused, "RateLimit-Remaining"));

        _clock.Advance(TimeSpan.FromSeconds(41));
        using var again = await client.SendAsync(Request(HttpMethod.Get, "/v1/test/json", peer: "203.0.113.50"), Cancel);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal("2", Header(again, "RateLimit-Remaining"));
    }

    [Fact]
    public async Task Callers_are_counted_apart_and_an_ipv6_64_counts_as_one()
    {
        using var client = _factory.CreateClient();
        var alice = NewAccount();
        var bob = NewAccount();
        var key = new Actor(ActorType.ApiKey, Guid.CreateVersion7(), null);

        await SpendAsync(client, () => Request(HttpMethod.Get, "/v1/test/json", actor: alice), 3);
        using var bobFirst = await client.SendAsync(Request(HttpMethod.Get, "/v1/test/json", actor: bob), Cancel);
        using var keyFirst = await client.SendAsync(Request(HttpMethod.Get, "/v1/test/json", actor: key), Cancel);

        await SpendAsync(client, () => Request(HttpMethod.Get, "/v1/test/json", peer: "2001:db8:1:2::1"), 3);
        using var sameSlash64 = await client.SendAsync(Request(HttpMethod.Get, "/v1/test/json", peer: "2001:db8:1:2::ffff"), Cancel);
        using var otherSlash64 = await client.SendAsync(Request(HttpMethod.Get, "/v1/test/json", peer: "2001:db8:1:3::1"), Cancel);

        Assert.Equal("2", Header(bobFirst, "RateLimit-Remaining"));
        Assert.Equal("5", Header(keyFirst, "RateLimit-Limit"));
        Assert.Equal(HttpStatusCode.TooManyRequests, sameSlash64.StatusCode);
        Assert.Equal(HttpStatusCode.OK, otherSlash64.StatusCode);
    }

    [Fact]
    public async Task A_refused_request_does_not_run_the_handler()
    {
        using var client = _factory.CreateClient();
        await SpendAsync(client, () => Request(HttpMethod.Post, "/v1/test/orders", """{"name":"x","quantity":1,"address":{"city":"y"}}""", peer: "203.0.113.60"), 3);

        using var refused = await client.SendAsync(Request(HttpMethod.Post, "/v1/test/orders", """{"name":"x","quantity":1,"address":{"city":"y"}}""", peer: "203.0.113.60"), Cancel);

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal(3, _factory.Services.GetRequiredService<ProbeCounters>()["orders"]);
    }

    [Theory]
    [InlineData("/healthz")]
    [InlineData("/readyz")]
    [InlineData("/console/")]
    public async Task Health_and_console_are_never_limited(string path)
    {
        using var client = _factory.CreateClient();
        for (var i = 0; i < 5; i++)
        {
            using var response = await client.SendAsync(Request(HttpMethod.Get, path, peer: "203.0.113.70"), Cancel);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.Null(Header(response, "RateLimit-Limit"));
        }
    }

    [Fact]
    public async Task Turning_limits_off_removes_them_and_their_headers()
    {
        await using var off = Create(UnreachableDatabase, new Dictionary<string, string>
        {
            ["Api:RateLimits:Enabled"] = "false",
            ["Api:RateLimits:Anonymous"] = "1",
        });
        using var client = off.CreateClient();

        for (var i = 0; i < 3; i++)
        {
            using var response = await client.GetAsync("/v1/test/json", Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Null(Header(response, "RateLimit-Limit"));
        }
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    private static async Task SpendAsync(HttpClient client, Func<HttpRequestMessage> request, int count)
    {
        for (var i = 0; i < count; i++)
        {
            using var message = request();
            using var response = await client.SendAsync(message, Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values)
            ? string.Join(", ", values)
            : null;
}
