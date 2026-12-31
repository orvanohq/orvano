// Request bodies are written inline so each call reads as the client sends it.
#pragma warning disable CA1861

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Outbound;
using static Orvano.IntegrationTests.AgentOAuthTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CliTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0105 end to end in one process: the API on <c>https://api.orvano.test</c> and the console on
/// <c>https://console.orvano.test</c>, what each answers, where people sign in, and the address of every link. The same
/// two hosts through the real Caddy are in <c>deploy/smoke-test.sh</c>.
/// </summary>
public sealed class ConsoleAddressTests : IClassFixture<PostgresFixture>, IDisposable
{
    private const string Api = "https://api.orvano.test";
    private const string Console = "https://console.orvano.test";

    private readonly PostgresFixture _postgres;
    private readonly DirectoryInfo _files = Directory.CreateTempSubdirectory("orvano-console-address-");

    public ConsoleAddressTests(PostgresFixture postgres)
    {
        _postgres = postgres;
        foreach (var file in (string[])["index.html", "404.html", "members/index.html", "unsubscribe/index.html", "assets/app.js", "icon.svg"])
        {
            var path = Path.Combine(_files.FullName, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file);
        }
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => _files.Delete(recursive: true);

    private async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartSplitAsync(IReadOnlyDictionary<string, string>? more = null,
        Action<IServiceCollection>? configure = null)
    {
        var settings = new Dictionary<string, string> { ["Api:PublicUrl"] = Api, ["Api:ConsoleUrl"] = Console, ["Console:RootPath"] = _files.FullName };
        foreach (var (key, value) in more ?? new Dictionary<string, string>())
        {
            settings[key] = value;
        }

        // The claim goes to http://localhost, the way `orvano server init` claims from inside the server (AC-6).
        return await StartAsync(_postgres, Cancel, settings, configure);
    }

    /// <summary>The same request, sent to <paramref name="origin"/>.</summary>
    private static HttpRequestMessage On(string origin, HttpRequestMessage request)
    {
        request.RequestUri = new Uri(origin + request.RequestUri!.OriginalString);
        return request;
    }

    private static HttpRequestMessage Get(string url, string? accept = null)
    {
        var request = ContractCheck.Skip(new HttpRequestMessage(HttpMethod.Get, url));
        if (accept is not null)
        {
            request.Headers.TryAddWithoutValidation("Accept", accept);
        }

        return request;
    }

    /// <summary>The refusal of a route on the wrong host, which names the right address and sets no cookie.</summary>
    private static async Task RefusedAsync(HttpClient client, HttpRequestMessage request, string rightAddress)
    {
        using var response = await client.SendAsync(ContractCheck.Skip(request), Cancel);
        var problem = await ProblemAsync(response, HttpStatusCode.NotFound, "route.not_found");
        Assert.Contains(rightAddress, problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Contains(rightAddress, problem.GetProperty("hint").GetString(), StringComparison.Ordinal);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    // covers: AC-4, AC-5
    [Fact]
    public async Task Each_host_serves_its_own_pages_and_sends_a_browser_to_the_other()
    {
        var (host, _, _) = await StartSplitAsync();
        await using var _h = host;
        using var client = host.Client();

        async Task Redirects(string from, string to, string? accept = null)
        {
            using var response = await client.SendAsync(Get(from, accept), Cancel);
            Assert.Equal((HttpStatusCode.Redirect, to), (response.StatusCode, response.Headers.Location?.OriginalString));
            Assert.True(response.Headers.CacheControl?.NoStore);
        }

        async Task Serves(string url, string body)
        {
            using var response = await client.SendAsync(Get(url), Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(body, await response.Content.ReadAsStringAsync(Cancel));
        }

        await Serves(Console + "/console/", "index.html");
        await Serves(Console + "/console/members/", "members/index.html");
        await Serves(Console + "/console/assets/app.js", "assets/app.js");
        await Redirects(Console + "/", "/console/", "text/html");

        await Redirects(Api + "/", Console + "/console/", "text/html");
        await Redirects(Api + "/console", Console + "/console");
        await Redirects(Api + "/console/", Console + "/console/");
        await Redirects(Api + "/console/members/?a=b%20c&d", Console + "/console/members/?a=b%20c&d");
        await Redirects(Api + "/console/index.html", Console + "/console/index.html");
        await Redirects(Api + "/console/no-such-page", Console + "/console/no-such-page");
        // The target's host is the setting's, whatever the path or the Host header says.
        await Redirects(Api + "/console//evil.example/", Console + "/console//evil.example/");
        await Redirects("https://unknown.example/console/", Console + "/console/");

        // End users open the unsubscribe page from emails they keep: it stays on the API address, with the files it loads.
        await Serves(Api + "/console/unsubscribe/", "unsubscribe/index.html");
        await Serves(Api + "/console/assets/app.js", "assets/app.js");
        await Serves(Api + "/console/icon.svg", "icon.svg");
        await Redirects(Console + "/console/unsubscribe/?a=b", Api + "/console/unsubscribe/?a=b");
    }

    // covers: AC-4
    [Theory]
    [InlineData("GET", "/healthz")]
    [InlineData("GET", "/readyz")]
    [InlineData("POST", "/mcp")]
    [InlineData("GET", "/.well-known/oauth-authorization-server")]
    [InlineData("GET", "/.well-known/oauth-protected-resource/mcp")]
    [InlineData("POST", "/oauth/register")]
    [InlineData("POST", "/oauth/token")]
    [InlineData("GET", "/auth/oauth/google/callback")]
    [InlineData("POST", "/github/webhook")]
    [InlineData("GET", "/sites/tls/ask?domain=a.example.com")]
    [InlineData("GET", "/fn/prj_01h2xcejqtf2nbrexx3vqjhp41/hello")]
    [InlineData("GET", "/v1/realtime")]
    [InlineData("GET", "/v1/api_key")]
    [InlineData("GET", "/v1/db/default/notes")]
    [InlineData("OPTIONS", "/v1/db/default/notes")]
    [InlineData("GET", "/v1/users")]
    [InlineData("POST", "/v1/auth/password/sign_in")]
    [InlineData("GET", "/v1/email/unsubscribe?token=a")]
    public async Task The_console_host_refuses_every_route_that_is_not_the_consoles(string method, string path)
    {
        await using var host = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase,
            settings: new Dictionary<string, string> { ["Api:PublicUrl"] = Api, ["Api:ConsoleUrl"] = Console });
        using var client = host.Client();
        using var response = await client.SendAsync(ContractCheck.Skip(new HttpRequestMessage(new HttpMethod(method), Console + path)
        {
            Headers = { { "Origin", Console }, { "Access-Control-Request-Method", "GET" } },
        }), Cancel);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = await ProblemAsync(response, HttpStatusCode.NotFound, "route.not_found");
        Assert.Contains(Api, problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    // covers: AC-7, AC-8
    [Fact]
    public async Task People_sign_in_on_the_console_host_only_and_the_cookie_counts_only_there()
    {
        var (host, owner, admin) = await StartSplitAsync();
        await using var _h = host;
        using var client = host.Client();

        HttpRequestMessage SignIn(string password = Password) =>
            new(HttpMethod.Post, "/v1/account/sessions") { Content = JsonContent.Create(new { email = Email, password }) };

        await RefusedAsync(client, On(Api, SignIn()), Console);
        await RefusedAsync(client, On(Api, SignIn("wrong password, never counted")), Console);
        await RefusedAsync(client, On(Api, Accept(new string('A', 43))), Console);
        await RefusedAsync(client, On(Api, new HttpRequestMessage(HttpMethod.Post, "/v1/setup/claim") { Content = JsonContent.Create(ClaimBody()) }), Console);
        await RefusedAsync(client, On(Api, new HttpRequestMessage(HttpMethod.Post, "/v1/account/password/recovery") { Content = JsonContent.Create(new { email = Email }) }), Console);
        await RefusedAsync(client, On(Api, new HttpRequestMessage(HttpMethod.Post, "/v1/account/password/reset") { Content = JsonContent.Create(new { token = "orc_x", password = Password }) }), Console);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.sign_in_failures", Cancel));

        var signIn = On(Console, SignIn());
        signIn.Headers.Add("Origin", Console);
        using var signedIn = await client.SendAsync(signIn, Cancel);
        var line = SetCookie(signedIn)!;
        var session = await SessionFromAsync(signedIn, HttpStatusCode.Created, Cancel);
        Assert.StartsWith("__Host-", line, StringComparison.Ordinal);
        Assert.DoesNotContain("domain=", line, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", line, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", line, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", line, StringComparison.OrdinalIgnoreCase);

        using (var read = await client.SendAsync(On(Console, Request(HttpMethod.Get, "/v1/account/session", session)), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }

        // A cookie left from before the split signs nobody in on the API host, for a read or a change.
        foreach (var old in (TestSession[])[session, admin])
        {
            using var read = await client.SendAsync(On(Api, Request(HttpMethod.Get, "/v1/account/session", old)), Cancel);
            await ProblemAsync(read, HttpStatusCode.Unauthorized, "auth.required");
            using var change = await client.SendAsync(On(Api, Request(HttpMethod.Post, "/v1/projects", old, new { name = "Never" })), Cancel);
            await ProblemAsync(change, HttpStatusCode.Unauthorized, "auth.required");
        }
    }

    // covers: AC-8
    [Theory]
    [InlineData(Console, "same-origin", true)]
    [InlineData(Api, "same-site", false)]
    [InlineData(null, "same-site", false)]
    [InlineData("https://evil.example", "cross-site", false)]
    public async Task A_change_with_the_cookie_must_come_from_the_console_address(string? origin, string site, bool allowed)
    {
        var (host, _, admin) = await StartSplitAsync();
        await using var _h = host;
        using var client = host.Client();

        var create = On(Console, Request(HttpMethod.Post, "/v1/projects", admin, new { name = "Store" }));
        var signIn = On(Console, new HttpRequestMessage(HttpMethod.Post, "/v1/account/sessions") { Content = JsonContent.Create(new { email = Email, password = Password }) });
        var recovery = On(Console, new HttpRequestMessage(HttpMethod.Post, "/v1/account/password/reset") { Content = JsonContent.Create(new { token = "orc_unknown", password = Password }) });
        foreach (var request in (HttpRequestMessage[])[create, signIn, recovery])
        {
            request.Headers.Add("Sec-Fetch-Site", site);
            if (origin is not null)
            {
                request.Headers.Add("Origin", origin);
            }

            using var response = await client.SendAsync(request, Cancel);
            Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
            if (!allowed)
            {
                await ProblemAsync(response, HttpStatusCode.Forbidden, "auth.csrf_failed");
            }
            else if (request != recovery)
            {
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            }
            else
            {
                // Past the origin check: the token itself is what is wrong.
                Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
            }
        }
    }

    // covers: AC-9, AC-7
    [Fact]
    public async Task A_cli_login_runs_on_the_api_address_and_is_approved_in_the_console()
    {
        var (host, _, admin) = await StartSplitAsync();
        await using var _h = host;
        using var client = host.Client();

        await RefusedAsync(client, On(Console, StartCliLogin()), Api);
        await RefusedAsync(client, On(Console, Exchange("orvano-device")), Api);

        using var started = await client.SendAsync(On(Api, StartCliLogin()), Cancel);
        var start = await JsonAsync(started, HttpStatusCode.OK, Cancel);
        Assert.Equal(Api + "/console/device/", start.GetProperty("verification_url").GetString());
        using (var page = await client.SendAsync(Get(Api + "/console/device/"), Cancel))
        {
            Assert.Equal(Console + "/console/device/", page.Headers.Location?.OriginalString);
        }

        using (var approved = await client.SendAsync(On(Console, Decide(admin, start.GetProperty("user_code").GetString()!)), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        }

        using var exchanged = await client.SendAsync(On(Api, Exchange(start.GetProperty("device_code").GetString()!)), Cancel);
        var token = (await JsonAsync(exchanged, HttpStatusCode.OK, Cancel)).GetProperty("token").GetString()!;
        using var projects = await client.SendAsync(On(Api, WithCli(HttpMethod.Get, "/v1/projects", token)), Cancel);
        Assert.Equal(HttpStatusCode.OK, projects.StatusCode);
    }

    // covers: AC-10
    [Fact]
    public async Task An_ai_client_keeps_the_api_address_and_consent_happens_on_the_console_host()
    {
        var (host, owner, admin) = await StartSplitAsync();
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var metadata = await JsonAsync(await client.SendAsync(Get(Api + "/.well-known/oauth-authorization-server"), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(Api, metadata.GetProperty("issuer").GetString());
        Assert.Equal(Api + "/oauth/authorize", metadata.GetProperty("authorization_endpoint").GetString());
        Assert.Equal(Api + "/oauth/token", metadata.GetProperty("token_endpoint").GetString());
        var resource = await JsonAsync(await client.SendAsync(Get(Api + "/.well-known/oauth-protected-resource/mcp"), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(Api + "/mcp", resource.GetProperty("resource").GetString());

        var clientId = await client.RegisterAsync(Cancel);
        var (verifier, challenge) = Pkce();
        var authorize = AuthorizeUrl(clientId, challenge, resource: Api + "/mcp");

        // The API address hands the browser on, with the query as it was, and writes nothing.
        using var first = await client.SendAsync(Get(Api + authorize), Cancel);
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal(Console + authorize, first.Headers.Location?.OriginalString);
        Assert.True(first.Headers.CacheControl?.NoStore);
        Assert.False(first.Headers.Contains("Set-Cookie"));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM ai.oauth_requests", Cancel));

        using var second = await client.SendAsync(Get(Console + authorize), Cancel);
        Assert.Equal(Console + "/console/authorize/", second.Headers.Location?.OriginalString);
        var handle = HandleOf(second)!;

        JsonElement request;
        using (var read = await client.SendAsync(On(Console, Consent(HttpMethod.Get, "/v1/agent_authorization", admin, handle)), Cancel))
        {
            request = await JsonAsync(read, HttpStatusCode.OK, Cancel);
        }

        var approval = new { request_tag = request.GetProperty("request_tag").GetString(), name = "Claude Code", scopes = new[] { "database.read" }, expires_in_seconds = (long?)null };
        using (var elsewhere = await client.SendAsync(On(Api, Consent(HttpMethod.Post, "/v1/agent_authorization/approve", admin, handle, project, approval)), Cancel))
        {
            await ProblemAsync(elsewhere, HttpStatusCode.Unauthorized, "auth.required");
        }

        using var approved = await client.SendAsync(On(Console, Consent(HttpMethod.Post, "/v1/agent_authorization/approve", admin, handle, project, approval)), Cancel);
        var redirect = QueryOf((await JsonAsync(approved, HttpStatusCode.OK, Cancel)).GetProperty("redirect_to").GetString()!);
        Assert.Equal(Api, redirect["iss"]);
        using var exchanged = await client.ExchangeAsync(clientId, redirect["code"], verifier, Cancel);
        var token = (await JsonAsync(exchanged, HttpStatusCode.OK, Cancel)).GetProperty("access_token").GetString()!;
        using var mcp = await client.SendAsync(On(Api, McpRaw.Post(token)), Cancel);
        Assert.Equal(HttpStatusCode.OK, mcp.StatusCode);
    }

    // covers: AC-11, AC-13
    [Fact]
    public async Task Every_link_uses_the_address_the_spec_gives_it()
    {
        var (host, _, admin) = await StartSplitAsync();
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var invitation = await client.InviteAsync(admin, "grace@orvano.example.com", "developer", Cancel);
        Assert.StartsWith(Console + "/console/invite/#", invitation.AcceptUrl, StringComparison.Ordinal);
        using (var accepted = await client.SendAsync(On(Console, Accept(invitation.Token)), Cancel))
        {
            Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        }

        // The callback of Google and Apple stays on the API address, though the console asked from its own.
        var providers = await JsonAsync(await client.SendAsync(On(Console, InProject(HttpMethod.Get, "/v1/oauth_providers", admin, project)), Cancel), HttpStatusCode.OK, Cancel);
        Assert.All(providers.GetProperty("data").EnumerateArray(),
            p => Assert.Equal($"{Api}/auth/oauth/{p.GetProperty("provider").GetString()}/callback", p.GetProperty("callback_url").GetString()));

        var setup = await JsonAsync(await client.SendAsync(On(Console, Request(HttpMethod.Get, "/v1/mcp_setup", admin)), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(Api, setup.GetProperty("server_url").GetString());

        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel);
        var overview = await JsonAsync(await client.SendAsync(On(Api, WithKey(HttpMethod.Get, "/v1/project/overview", agent)), Cancel), HttpStatusCode.OK, Cancel);
        var text = overview.GetRawText();
        Assert.Contains($"{Console}/console/project/overview/?project={project}", text, StringComparison.Ordinal);
        Assert.Contains($"\"{Api}", text, StringComparison.Ordinal);
    }

    // covers: AC-12
    [Fact]
    public async Task The_console_host_is_one_of_the_servers_own()
    {
        var (host, _, admin) = await DomainsTestSupport.StartWithDomainsAsync(_postgres, new FakeDomainDns(),
            new Dictionary<string, string> { ["Api:PublicUrl"] = Api, ["Api:ConsoleUrl"] = Console });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        foreach (var domain in (string[])["console.orvano.test", "CONSOLE.orvano.test.", "api.orvano.test"])
        {
            using var response = await client.SendAsync(DomainsTestSupport.Domains(HttpMethod.Post, "", admin, project, new { domain }), Cancel);
            await ProblemAsync(response, HttpStatusCode.UnprocessableEntity, "domain.reserved");
        }

        // A request Caddy marked as a custom domain's never reaches the console, whatever its Host says.
        var marked = Get(Console + "/console/");
        marked.Headers.Add("Orvano-Custom-Domain", "1");
        using var custom = await client.SendAsync(marked, Cancel);
        Assert.Equal(HttpStatusCode.NotFound, custom.StatusCode);

        Assert.Contains("console.orvano.test", host.Services.GetRequiredService<IOptions<OutboundOptions>>().Value.Hosts);
    }

    // covers: AC-3
    [Theory]
    [InlineData("https://api.orvano.test:8443", "Api:ConsoleUrl")]
    [InlineData("http://console.localhost", "Api:ConsoleUrl")]
    [InlineData("https://sites.orvano.test", "Sites:BaseUrl")]
    [InlineData("https://console.sites.orvano.test", "Sites:BaseUrl")]
    public async Task A_bad_console_address_stops_startup(string console, string setting)
    {
        await using var host = new OrvanoAppFactory(await _postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string>
        {
            ["Api:PublicUrl"] = Api,
            ["Api:ConsoleUrl"] = console,
            ["Sites:BaseUrl"] = "https://sites.orvano.test",
        });
        var failure = host.StartupValidationFailure();
        Assert.NotNull(failure);
        Assert.Contains(setting, failure.Message, StringComparison.Ordinal);
        Assert.Contains("ORVANO_CONSOLE_DOMAIN", failure.Message, StringComparison.Ordinal);
    }

    // covers: AC-2
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Without_a_console_address_one_host_serves_everything(string? value)
    {
        var more = new Dictionary<string, string> { ["Api:PublicUrl"] = Api, ["Console:RootPath"] = _files.FullName };
        if (value is not null)
        {
            more["Api:ConsoleUrl"] = value;
        }

        var (host, _, _) = await StartAsync(_postgres, Cancel, more);
        await using var _h = host;
        using var client = host.Client();

        foreach (var path in (string[])["/console/", "/console/unsubscribe/", "/healthz", "/.well-known/oauth-authorization-server"])
        {
            using var response = await client.SendAsync(Get(Api + path), Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using (var plain = await client.SendAsync(Get(Api + "/", "text/html"), Cancel))
        {
            Assert.Equal("/console/", plain.Headers.Location?.OriginalString);
        }

        using var signedIn = await client.SendAsync(
            On(Api, new HttpRequestMessage(HttpMethod.Post, "/v1/account/sessions") { Content = JsonContent.Create(new { email = Email, password = Password }) }), Cancel);
        var session = await SessionFromAsync(signedIn, HttpStatusCode.Created, Cancel);
        using var read = await client.SendAsync(On(Api, Request(HttpMethod.Get, "/v1/account/session", session)), Cancel);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
    }
}
