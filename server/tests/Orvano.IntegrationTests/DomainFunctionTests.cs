using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Modules.Sites.Domains;
using Orvano.Wire.Sandbox;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CallTestSupport;
using static Orvano.IntegrationTests.DomainsTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>A function on its own domain (spec 0083, AC-10 and AC-12): the whole path, cookies both ways, its own headers, the refusals and the detach.</summary>
public sealed class DomainFunctionTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] AnyCaller = ["any"];

    [Fact]
    public async Task A_function_domain_gets_the_whole_path_and_cookies_and_answers_with_its_own_headers()
    {
        var executor = new FakeExecutor
        {
            InvokeBehavior = _ => Task.FromResult(new SandboxInvocationResult(SandboxOutcome.Ok, 200,
                new Dictionary<string, string>
                {
                    ["Content-Type"] = "text/html",
                    ["Set-Cookie"] = "sid=1; Path=/; Secure; HttpOnly; Expires=Wed, 21 Oct 2026 07:28:00 GMT\ntheme=dark; Path=/",
                    ["Content-Security-Policy"] = "default-src 'self'",
                    ["Strict-Transport-Security"] = "max-age=63072000",
                    ["Access-Control-Allow-Origin"] = "https://app.example.com",
                    ["X-Content-Type-Options"] = "sniff",
                    ["Orvano-Thing"] = "dropped",
                },
                Convert.ToBase64String(Encoding.UTF8.GetBytes("<p>hi</p>")), 5, true, "sbx_fake")),
        };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        var dns = (FakeDomainDns)host.Services.GetRequiredService<IDomainDns>();
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "FnDomain", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller);
        dns.PublishFor(await client.AddDomainAsync(admin, project, "app.example.test", new { function = "hello" }));
        var verified = await client.VerifyDomainAsync(admin, project, "app.example.test");
        Assert.True(verified.GetProperty("active").GetBoolean());
        Assert.Equal("function", verified.GetProperty("target").GetProperty("kind").GetString());
        Assert.Equal("hello", verified.GetProperty("target").GetProperty("function").GetString());
        Assert.Equal(HttpStatusCode.OK, await client.AskAsync("app.example.test"));

        using var request = OnDomain(HttpMethod.Get, "app.example.test", "/orders/42%2F7?x=1");
        request.Headers.TryAddWithoutValidation("Cookie", "a=1");
        request.Headers.TryAddWithoutValidation("Origin", "https://app.example.com");
        using var response = await client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("<p>hi</p>", await response.Content.ReadAsStringAsync(Cancel));

        var sent = Assert.Single(executor.Invocations);
        Assert.Equal("/orders/42%2F7", sent.Request.Path);
        Assert.Equal("x=1", sent.Request.Query);
        Assert.Equal("a=1", sent.Request.Headers!["Cookie"]);
        Assert.Equal("guest", sent.Request.Headers["Orvano-Caller"]);

        Assert.Equal(["sid=1; Path=/; Secure; HttpOnly; Expires=Wed, 21 Oct 2026 07:28:00 GMT", "theme=dark; Path=/"], response.Headers.GetValues("Set-Cookie"));
        Assert.Equal("default-src 'self'", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("max-age=63072000", response.Headers.GetValues("Strict-Transport-Security").Single());
        Assert.Equal("https://app.example.com", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Single(response.Headers.GetValues("Orvano-Run"));
        Assert.False(response.Headers.Contains("Orvano-Thing"));

        // No preflight of Orvano's: an OPTIONS request is the function's.
        using (var options = await client.SendAsync(OnDomain(HttpMethod.Options, "app.example.test", "/"), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, options.StatusCode);
        }

        Assert.Equal(2, executor.Invocations.Count);
        Assert.Equal(["ok http guest 1", "ok http guest 1"], await RunsAsync(owner, project));

        // An agent token is still refused, as on /fn.
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["functions.write"]);
        using var asAgent = OnDomain(HttpMethod.Get, "app.example.test", "/");
        asAgent.Headers.TryAddWithoutValidation("Authorization", "Bearer " + agent);
        await ProblemAsync(await client.SendAsync(asAgent, Cancel), HttpStatusCode.Forbidden, "auth.forbidden");

        // Detached, the domain answers the same 404 as a missing function, and the site server never sees it.
        await JsonAsync(await client.SendAsync(Domains(HttpMethod.Patch, "/app.example.test", admin, project, new { target = (object?)null }), Cancel),
            HttpStatusCode.OK, Cancel);
        using var gone = await client.SendAsync(OnDomain(HttpMethod.Get, "app.example.test", "/"), Cancel);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Equal(2, executor.Invocations.Count);
    }

    [Fact]
    public async Task Deleting_the_function_detaches_its_domains_through_the_consumer_job()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        var dns = (FakeDomainDns)host.Services.GetRequiredService<IDomainDns>();
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "FnDelete", Cancel);
        await client.DeployedAsync(host, admin, project, AnyCaller);
        dns.PublishFor(await client.AddDomainAsync(admin, project, "app.example.test", new { function = "hello" }));
        await client.VerifyDomainAsync(admin, project, "app.example.test");
        await host.DeliverToConsumerAsync("sites_functions");

        using (var deleted = await client.SendAsync(Fn(HttpMethod.Delete, "/hello", admin, project), Cancel))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }

        await ProblemAsync(await client.SendAsync(OnDomain(HttpMethod.Get, "app.example.test", "/"), Cancel), HttpStatusCode.NotFound, "function.not_found");
        await host.DeliverToConsumerAsync("sites_functions");
        await host.RunDueJobsAsync();
        var domain = await JsonAsync(await client.SendAsync(Domains(HttpMethod.Get, "/app.example.test", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, domain.GetProperty("target").ValueKind);
        Assert.Equal(["domain.created", "domain.verified", "domain.updated"], await DomainAuditAsync(owner, project));
    }
}
