using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Outbound;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Whose address counts, and what a crowded one may cost its neighbors (spec 0101, AC-1, AC-8, AC-9 and AC-14).</summary>
public sealed class CallerAddressTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Shared = "203.0.113.50";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // ---- AC-1: recently accepted credentials ------------------------------------------------------------------

    [Fact]
    public async Task Wrong_credentials_from_a_shared_address_never_refuse_the_ones_that_work()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, configure: services => RejectionLimits.Pin(services, new ManualClock()));
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.SignedInUserAsync(key, project, Cancel);

        for (var i = 0; i < RejectionLimiter.MaxRejectedPerWindow; i++)
        {
            (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", "ork_" + Random48(), peer: Shared), Cancel)).Dispose();
            (await client.SendAsync(Refresh(project, "orr_" + Random48(), peer: Shared), Cancel)).Dispose();
            using var cookie = ApiTestHost.Request(HttpMethod.Get, "/v1/account/session", peer: Shared);
            cookie.Headers.Add("Cookie", $"{CookieName}={Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}");
            (await client.SendAsync(cookie, Cancel)).Dispose();
        }

        // The limiters are full: one more unknown key is not looked up, and says so.
        using (var flooded = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", "ork_" + Random48(), peer: Shared), Cancel))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, flooded.StatusCode);
        }

        using (var known = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", key, peer: Shared), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, known.StatusCode);
        }

        using (var session = Request(HttpMethod.Get, "/v1/account/session", admin))
        {
            session.Headers.Add(ApiTestHost.PeerHeader, Shared);
            using var answer = await client.SendAsync(session, Cancel);
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        }

        // A refresh token was never presented before: it is remembered from its issue, and so is the one it turns into.
        var first = await JsonAsync(await client.SendAsync(Refresh(project, user.RefreshToken, peer: Shared), Cancel), HttpStatusCode.OK, Cancel);
        await JsonAsync(await client.SendAsync(Refresh(project, first.GetProperty("refresh_token").GetString(), peer: Shared), Cancel), HttpStatusCode.OK, Cancel);
    }

    [Fact]
    public async Task A_revoked_key_loses_its_place_past_a_full_limiter()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, configure: services => RejectionLimits.Pin(services, new ManualClock()));
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (body, key) = await client.CreateKeyAsync(admin, project, Cancel);
        for (var i = 0; i < RejectionLimiter.MaxRejectedPerWindow; i++)
        {
            (await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", "ork_" + Random48(), peer: Shared), Cancel)).Dispose();
        }

        using (var works = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", key, peer: Shared), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, works.StatusCode);
        }

        (await client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Delete, $"/v1/api_keys/{body.GetProperty("id").GetString()}", admin, project), Cancel)).Dispose();

        // Looked up once more, which finds it revoked; after that it counts as any other key that does not work.
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", key, peer: Shared), Cancel),
            HttpStatusCode.Unauthorized, "api_key.revoked");
        using var limited = await client.SendAsync(WithKey(HttpMethod.Get, "/v1/api_key", key, peer: Shared), Cancel);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    // ---- AC-1: the sandbox source -----------------------------------------------------------------------------

    [Fact]
    public async Task Only_a_source_the_executor_signed_becomes_the_client_address()
    {
        await using var host = ApiTestHost.Create(ApiTestHost.UnreachableDatabase);
        using var client = host.CreateClient();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        Assert.Equal("10.210.4.1", await IpAsync(client, "172.20.0.5", ("Orvano-Sandbox-Source", Signed("10.210.4.1", now, OrvanoAppFactory.TestExecutorToken))));
        Assert.Equal("172.20.0.5", await IpAsync(client, "172.20.0.5", ("Orvano-Sandbox-Source", Signed("10.210.4.1", now, new string('x', 32)))));
        Assert.Equal("172.20.0.5", await IpAsync(client, "172.20.0.5", ("Orvano-Sandbox-Source", Signed("10.210.4.1", now - 120, OrvanoAppFactory.TestExecutorToken))));
        Assert.Equal("172.20.0.5", await IpAsync(client, "172.20.0.5", ("Orvano-Sandbox-Source", "10.210.4.1")));
    }

    // ---- AC-14: the named proxies -----------------------------------------------------------------------------

    [Fact]
    public async Task A_neighbor_on_a_private_address_cannot_name_a_client_when_the_proxy_is_named()
    {
        await using var host = ApiTestHost.Create(ApiTestHost.UnreachableDatabase, new Dictionary<string, string> { ["Api:ProxyHosts"] = "caddy" },
            services => services.Replace(ServiceDescriptor.Singleton<IOutboundDns>(new CaddyDns())));
        using var client = host.CreateClient();

        Assert.Equal("203.0.113.9", await IpAsync(client, "172.20.0.2", ("X-Forwarded-For", "203.0.113.9")));
        Assert.Equal("172.20.0.7", await IpAsync(client, "172.20.0.7", ("X-Forwarded-For", "203.0.113.9")));
    }

    // ---- AC-8: console sign in per address --------------------------------------------------------------------

    [Fact]
    public async Task Guesses_across_many_emails_stop_at_the_addresss_own_limit()
    {
        var (host, _, _) = await StartWithUsersAsync(postgres, Cancel, new Dictionary<string, string> { ["Auth:SignIn:MaxFailuresPerAddress"] = "6" });
        await using var _h = host;
        using var client = host.Client();

        // Good sign ins never count.
        for (var i = 0; i < 8; i++)
        {
            using var good = await client.SendAsync(SignIn(Email, Password, Shared), Cancel);
            Assert.Equal(HttpStatusCode.Created, good.StatusCode);
        }

        for (var i = 0; i < 6; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(SignIn($"nobody{i}@example.com", "wrong password here", Shared), Cancel),
                HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        }

        using var refused = await client.SendAsync(SignIn(Email, Password, Shared), Cancel);
        await ApiTestHost.ProblemAsync(refused, HttpStatusCode.TooManyRequests, "auth.sign_in_throttled");
        Assert.NotNull(refused.Headers.RetryAfter);

        // The account itself is not locked: its owner signs in from anywhere else.
        using var elsewhere = await client.SendAsync(SignIn(Email, Password, "203.0.113.51"), Cancel);
        Assert.Equal(HttpStatusCode.Created, elsewhere.StatusCode);
    }

    private static HttpRequestMessage SignIn(string email, string password, string peer) =>
        ApiTestHost.Request(HttpMethod.Post, "/v1/account/sessions", new { email, password }, peer: peer);

    private static async Task<string?> IpAsync(HttpClient client, string peer, (string Name, string Value) header)
    {
        using var request = ApiTestHost.Request(HttpMethod.Get, "/v1/test/ip", peer: peer);
        request.Headers.TryAddWithoutValidation(header.Name, header.Value);
        using var response = await client.SendAsync(request, Cancel);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        return json.RootElement.GetProperty("ip").GetString();
    }

    // Written out by hand, so the test fails if the executor and orvano ever drift together.
    private static string Signed(string address, long at, string token)
    {
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), "orvano.sandbox_source.v1"u8);
        var signed = $"v1.{address}.{at}";
        return $"{signed}.{Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(signed)))}";
    }

    private static string Random48() => RandomNumberGenerator.GetString("0123456789abcdefghjkmnpqrstvwxyz", 48);

    private sealed class CaddyDns : IOutboundDns
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
            Task.FromResult<IPAddress[]>(host == "caddy" ? [IPAddress.Parse("172.20.0.2")] : []);
    }
}
