using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.OidcStub;
using static Orvano.IntegrationTests.OAuthTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// The settings of spec 0022 are checked at startup, the discovery cache keeps its last good copy, the metrics are
/// recorded (AC-16), and the callback is the one route outside <c>/v1</c> (AC-14).
/// </summary>
public sealed class OAuthSettingsTests(PostgresFixture postgres, OidcStubFixture oidc) : IClassFixture<PostgresFixture>, IClassFixture<OidcStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Auth:OAuth:FlowLifetime", "00:01:59")]
    [InlineData("Auth:OAuth:FlowLifetime", "00:30:01")]
    [InlineData("Auth:OAuth:CodeLifetime", "00:00:59")]
    [InlineData("Auth:OAuth:CodeLifetime", "00:10:01")]
    [InlineData("Auth:OAuth:Timeout", "00:00:00.500")]
    [InlineData("Auth:OAuth:Timeout", "00:01:01")]
    [InlineData("Auth:OAuth:CallbackBaseUrl", "https://orvano.example.com/path")]
    [InlineData("Auth:OAuth:CallbackBaseUrl", "ftp://orvano.example.com")]
    [InlineData("Auth:OAuth:Google:DiscoveryUrl", "http://accounts.example.com/.well-known/openid-configuration")]
    [InlineData("Auth:OAuth:Apple:DiscoveryUrl", "not a url")]
    public async Task A_setting_out_of_range_stops_startup_and_names_the_setting(string setting, string value)
    {
        await using var host = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string> { [setting] = value });

        var failure = host.StartupValidationFailure();

        Assert.NotNull(failure);
        Assert.Contains(setting, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_outage_after_a_good_read_keeps_serving_the_cached_discovery()
    {
        var stub = oidc.Reset();
        var (host, _, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        await client.StartOAuthAsync(project, "google", Pkce.New(), Cancel);

        stub.Fault = StubFault.DiscoveryDown;

        await client.StartOAuthAsync(project, "google", Pkce.New(), Cancel);
    }

    [Fact]
    public async Task Every_flow_records_its_metric()
    {
        var measured = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "Orvano.Auth")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.Start();

        var stub = oidc.Reset();
        var (host, _, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);

        // A new user, then the same account again; a cancel; a bad state; a made up code.
        await client.SignInWithOAuthAsync(stub, project, "google", Cancel);
        await client.SignInWithOAuthAsync(stub, project, "google", Cancel);
        using (var _ = await client.CallbackAsync(stub.Approve(await client.StartOAuthAsync(project, "apple", Pkce.New(), Cancel), cancel: true), Cancel))
        {
        }

        using (var _ = await client.GetAsync(new Uri("/auth/oauth/google/callback?state=nope&code=x", UriKind.Relative), Cancel))
        {
        }

        using (var _ = await client.SendAsync(OAuthSignIn(project, "ore_" + new string('a', 48), Pkce.New().Verifier), Cancel))
        {
        }

        foreach (var expected in new[]
        {
            "orvano.auth.oauth.flows_started provider=google",
            "orvano.auth.oauth.flows_started provider=apple",
            "orvano.auth.oauth.callbacks provider=google result=authorized",
            "orvano.auth.oauth.callbacks provider=apple result=cancelled",
            "orvano.auth.oauth.callbacks provider=google result=state_invalid",
            "orvano.auth.oauth.sign_ins provider=google result=created",
            "orvano.auth.oauth.sign_ins provider=google result=signed_in",
            "orvano.auth.user_sessions.started method=google",
        })
        {
            Assert.Contains(expected, measured);
        }

        Assert.Contains("orvano.auth.oauth.sign_ins provider=unknown result=code_invalid", measured);
    }

    [Fact]
    public async Task The_callback_is_the_one_route_outside_v1_with_get_and_post_and_no_contract_entry()
    {
        var stub = oidc.Reset();
        var (host, _, _) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();

        var callbacks = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.Contains("oauth", StringComparison.Ordinal) == true && e.RoutePattern.RawText?.StartsWith("/v1", StringComparison.Ordinal) != true)
            .ToList();
        var callback = Assert.Single(callbacks);
        Assert.Equal("/auth/oauth/{provider}/callback", callback.RoutePattern.RawText);
        Assert.Equal(["GET", "POST"], callback.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Order(StringComparer.Ordinal));

        var contract = await (await client.GetAsync(new Uri("/v1/contract/openapi", UriKind.Relative), Cancel)).Content.ReadAsStringAsync(Cancel);
        using var document = JsonDocument.Parse(contract);
        Assert.DoesNotContain(document.RootElement.GetProperty("paths").EnumerateObject(), p => p.Name.Contains("callback", StringComparison.Ordinal));

        // It builds its own problem answer, with no /v1 stage: no Orvano-Project needed, no idempotency, no CSRF.
        using var refused = await client.PostAsync(new Uri("/auth/oauth/apple/callback", UriKind.Relative), new FormUrlEncodedContent([new("state", "nope")]), Cancel);
        await ApiTestHost.ProblemAsync(refused, HttpStatusCode.BadRequest, "auth.oauth_state_invalid");
        Assert.Equal("no-store", refused.Headers.CacheControl?.ToString());
    }
}
