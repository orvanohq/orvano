using System.Net;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>A forwarding key names the end user's address (spec 0026, AC-13 to AC-15).</summary>
public sealed class ForwardingTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string RealPeer = "10.20.0.1";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_forwarded_sign_in_records_the_forwarded_address_and_counts_the_limits_against_it()
    {
        var (host, owner, admin) = await StartAsync(new Dictionary<string, string>
        {
            ["Auth:Limits:Enabled"] = "true",
            ["Auth:Limits:Defaults:SignInPerIp:Max"] = "2",
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (keyBody, forwarding) = await client.CreateKeyAsync(admin, project, Cancel, scopes: [ApiScopes.AuthForwardClientIp], name: "Next.js");
        await client.SignUpAsync(project, "ada@example.com", Cancel);

        await JsonAsync(await client.SendAsync(Forwarded(SignIn(project, UserPassword), forwarding, "203.0.113.5"), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Contains("203.0.113.5", await ColumnAsync(owner, "SELECT host(ip) FROM auth.user_sessions ORDER BY created_at DESC LIMIT 1", Cancel));
        Assert.NotEqual(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.api_keys WHERE last_used_at IS NOT NULL AND core.typeid('key', id) = $1", Cancel,
            keyBody.GetProperty("id").GetString()!));

        // The forwarded address has used one of its two; one more, then it is refused while others pass.
        await ApiTestHost.ProblemAsync(await client.SendAsync(Forwarded(SignIn(project, "wrong one"), forwarding, "203.0.113.5"), Cancel),
            HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Forwarded(SignIn(project, "wrong two"), forwarding, "203.0.113.5"), Cancel),
            HttpStatusCode.TooManyRequests, "auth.rate_limited");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Forwarded(SignIn(project, "wrong two"), forwarding, "203.0.113.6"), Cancel),
            HttpStatusCode.Unauthorized, "auth.invalid_credentials");

        // An IPv4 mapped IPv6 address is the IPv4 address.
        await ApiTestHost.ProblemAsync(await client.SendAsync(Forwarded(SignIn(project, "wrong three"), forwarding, "::ffff:203.0.113.5"), Cancel),
            HttpStatusCode.TooManyRequests, "auth.rate_limited");

        // The app server's own address was never counted.
        await ApiTestHost.ProblemAsync(await client.SendAsync(SignIn(project, "wrong four"), Cancel), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        await ApiTestHost.ProblemAsync(await client.SendAsync(SignIn(project, "wrong five"), Cancel), HttpStatusCode.Unauthorized, "auth.invalid_credentials");
    }

    [Theory]
    [InlineData("key only", HttpStatusCode.BadRequest, "request.invalid")]
    [InlineData("ip only", HttpStatusCode.BadRequest, "request.invalid")]
    [InlineData("1.2.3.4:80", HttpStatusCode.BadRequest, "request.invalid")]
    [InlineData("[2001:db8::1]", HttpStatusCode.BadRequest, "request.invalid")]
    [InlineData("fe80::1%eth0", HttpStatusCode.BadRequest, "request.invalid")]
    [InlineData("127.1", HttpStatusCode.BadRequest, "request.invalid")]
    [InlineData("1.2.3.4, 5.6.7.8", HttpStatusCode.BadRequest, "request.invalid")]
    [InlineData("twice", HttpStatusCode.BadRequest, "request.invalid")]
    [InlineData("malformed key", HttpStatusCode.Unauthorized, "api_key.invalid")]
    [InlineData("unknown key", HttpStatusCode.Unauthorized, "api_key.invalid")]
    [InlineData("revoked key", HttpStatusCode.Unauthorized, "api_key.revoked")]
    [InlineData("key without the scope", HttpStatusCode.Forbidden, "auth.scope_required")]
    [InlineData("key of another project", HttpStatusCode.Forbidden, "project.mismatch")]
    public async Task A_bad_forwarding_header_pair_is_refused_with_its_code_on_an_anonymous_endpoint(string @case, HttpStatusCode status, string code)
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (other, _) = await client.ProjectWithKeyAsync(admin, Cancel, "Other");
        var (_, forwarding) = await client.CreateKeyAsync(admin, project, Cancel, scopes: [ApiScopes.AuthForwardClientIp]);

        var request = SignIn(project, UserPassword);
        switch (@case)
        {
            case "key only":
                request.Headers.Add(ApiHeaders.ForwardingKey, forwarding);
                break;
            case "ip only":
                request.Headers.Add(ApiHeaders.ClientIp, "203.0.113.5");
                break;
            case "twice":
                request = Forwarded(request, forwarding, "203.0.113.5");
                request.Headers.Add(ApiHeaders.ClientIp, "203.0.113.6");
                break;
            case "malformed key":
                request = Forwarded(request, "ork_short", "203.0.113.5");
                break;
            case "unknown key":
                request = Forwarded(request, "ork_" + new string('0', 48), "203.0.113.5");
                break;
            case "revoked key":
                var (revoked, revokedSecret) = await client.CreateKeyAsync(admin, project, Cancel, scopes: [ApiScopes.AuthForwardClientIp], name: "Old");
                Assert.True((await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/api_keys/{revoked.GetProperty("id").GetString()}", admin, project), Cancel)).IsSuccessStatusCode);
                request = Forwarded(request, revokedSecret, "203.0.113.5");
                break;
            case "key without the scope":
                var (_, working) = await client.CreateKeyAsync(admin, project, Cancel, scopes: [ApiScopes.AuthRead]);
                request = Forwarded(request, working, "203.0.113.5");
                break;
            case "key of another project":
                var (_, foreign) = await client.CreateKeyAsync(admin, other, Cancel, scopes: [ApiScopes.AuthForwardClientIp]);
                request = Forwarded(request, foreign, "203.0.113.5");
                break;
            default:
                request = Forwarded(request, forwarding, @case);
                break;
        }

        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(request, Cancel), status, code);
        Assert.DoesNotContain(forwarding, problem.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
    }

    [Fact]
    public async Task The_headers_are_ignored_where_forwarding_does_not_apply()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);

        // A management endpoint reads the settings as usual.
        var read = InProject(HttpMethod.Get, "/v1/auth/security_settings", admin, project);
        read.Headers.Add(ApiHeaders.ClientIp, "not an address");
        await JsonAsync(await client.SendAsync(read, Cancel), HttpStatusCode.OK, Cancel);

        // No Orvano-Project: the endpoint's own answer, not a forwarding refusal.
        var noProject = Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", null, new { email = "ada@example.com", password = UserPassword }, RealPeer);
        noProject.Headers.Add(ApiHeaders.ClientIp, "not an address");
        await ApiTestHost.ProblemAsync(await client.SendAsync(noProject, Cancel), HttpStatusCode.BadRequest, "project.required");
    }

    [Fact]
    public async Task A_forwarding_key_holds_no_other_scope()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/api_keys", admin, project,
            new { name = "Both", scopes = new[] { ApiScopes.AuthForwardClientIp, ApiScopes.AuthRead } }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
        Assert.Equal(("scopes", "forward_scope_alone"), (error.GetProperty("field").GetString(), error.GetProperty("code").GetString()));

        var (body, _) = await client.CreateKeyAsync(admin, project, Cancel, scopes: [ApiScopes.AuthForwardClientIp, ApiScopes.AuthForwardClientIp]);
        Assert.Equal([ApiScopes.AuthForwardClientIp], body.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()));
    }

    [Fact]
    public async Task Forwarded_requests_also_count_against_their_key_at_the_server_tier()
    {
        var (host, _, admin) = await StartAsync(new Dictionary<string, string> { ["Api:RateLimits:Server"] = "3" });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (_, forwarding) = await client.CreateKeyAsync(admin, project, Cancel, scopes: [ApiScopes.AuthForwardClientIp]);

        for (var i = 0; i < 3; i++)
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(Forwarded(SignIn(project, "wrong"), forwarding, $"198.51.100.{i}"), Cancel),
                HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        }

        using var refused = await client.SendAsync(Forwarded(SignIn(project, "wrong"), forwarding, "198.51.100.9"), Cancel);
        await ApiTestHost.ProblemAsync(refused, HttpStatusCode.TooManyRequests, "rate_limit.exceeded");
        Assert.True(refused.Headers.Contains(ApiHeaders.RetryAfter));
    }

    private static HttpRequestMessage SignIn(string project, string password) =>
        Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email = "ada@example.com", password }, RealPeer);

    private static HttpRequestMessage Forwarded(HttpRequestMessage request, string key, string address)
    {
        request.Headers.TryAddWithoutValidation(ApiHeaders.ForwardingKey, key);
        request.Headers.TryAddWithoutValidation(ApiHeaders.ClientIp, address);
        return request;
    }

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(IReadOnlyDictionary<string, string>? settings = null) =>
        ProjectTestSupport.StartAsync(postgres, Cancel, settings, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
        });
}
