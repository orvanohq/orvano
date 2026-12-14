using Orvano.Sdk.Tests.Support;

namespace Orvano.Sdk.Tests;

/// <summary>
/// Spec 0073, AC-5, AC-6 and AC-8 at the Beta bar: the key or agent token goes only into each request's
/// <c>Authorization</c> header, never into an exception's message or text, a shared client, or the server's own text.
/// </summary>
public sealed class SecretTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> Failures => ["problem", "plain", "redirect", "dropped", "timeout", "bad json"];

    // covers: AC-5, AC-8
    [Theory]
    [MemberData(nameof(Failures))]
    public async Task No_failure_holds_the_key(string failure)
    {
        var handler = Failing(new FakeHandler(), failure);
        var error = await Assert.ThrowsAnyAsync<OrvanoException>(
            () => Fakes.Fixture(handler, maxAttempts: 1, timeout: TimeSpan.FromMilliseconds(50)).Widget.GetAsync("wdg_1", Token));

        AssertClean(error, Fakes.ApiKey);
        Assert.Equal("Bearer " + Fakes.ApiKey, Assert.Single(handler.Seen).Header("Authorization"));
    }

    // covers: AC-5, AC-8
    [Theory]
    [MemberData(nameof(Failures))]
    public async Task No_failure_holds_the_agent_token(string failure)
    {
        var handler = Failing(new FakeHandler(), failure);
        using var orvano = OrvanoServer.Create(new OrvanoServerOptions
        {
            Url = new Uri(Fakes.Url),
            Project = Fakes.Project,
            AgentToken = Fakes.AgentToken,
            HttpClient = new HttpClient(handler),
            MaxAttempts = 1,
            Timeout = TimeSpan.FromMilliseconds(50),
        }, Fakes.Seams());

        var error = await Assert.ThrowsAnyAsync<OrvanoException>(() => orvano.User.GetAsync("usr_1", Token));

        AssertClean(error, Fakes.AgentToken);
        Assert.Equal("Bearer " + Fakes.AgentToken, Assert.Single(handler.Seen).Header("Authorization"));
    }

    // covers: AC-6
    [Fact]
    public async Task A_shared_client_never_takes_the_key()
    {
        var handler = new FakeHandler().Json(200, """{"id":"wdg_1","name":"a","status":"on","count":1,"created_at":"2026-01-01T00:00:00Z"}""")
            .Json(200, """{"id":"wdg_1","name":"a","status":"on","count":1,"created_at":"2026-01-01T00:00:00Z"}""");
        using var shared = new HttpClient(handler);
        using (var orvano = OrvanoServer.Create(new OrvanoServerOptions
        {
            Url = new Uri(Fakes.Url),
            Project = Fakes.Project,
            ApiKey = Fakes.ApiKey,
            HttpClient = shared,
        }, Fakes.Seams()))
        {
            Assert.DoesNotContain(Fakes.ApiKey, orvano.ToString(), StringComparison.Ordinal);
            await Assert.ThrowsAnyAsync<OrvanoException>(() => orvano.User.GetAsync("usr_1", Token));
        }

        Assert.Null(shared.DefaultRequestHeaders.Authorization);
        Assert.False(shared.DefaultRequestHeaders.Contains("Orvano-Project"));

        // The same client, used by other code after the server is gone, sends no credential of ours.
        using var after = await shared.GetAsync(new Uri(Fakes.Url + "/elsewhere"), Token);
        Assert.Null(handler.Seen[^1].Header("Authorization"));
    }

    private static FakeHandler Failing(FakeHandler handler, string failure) => failure switch
    {
        "problem" => handler.Problem(401, "api_key.invalid"),
        "plain" => handler.Plain(500, "Internal error"),
        "redirect" => handler.Plain(302, "", ("Location", "https://elsewhere.example")),
        "dropped" => handler.Drop(),
        "timeout" => handler.Hang(),
        "bad json" => handler.Json(200, "{not json"),
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null),
    };

    private static void AssertClean(Exception error, string secret)
    {
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            Assert.DoesNotContain(secret, e.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("Bearer", e.Message, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret[..12], error.ToString(), StringComparison.Ordinal);
    }
}
