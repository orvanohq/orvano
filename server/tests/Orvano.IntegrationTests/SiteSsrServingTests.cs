using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Executor;
using Orvano.Modules.Sites;
using Orvano.Modules.Sites.Serving;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0082 serving through a scripted executor: the forwarding rules, failures, env and secrets, and the site logs (AC-8, AC-10 to AC-12).</summary>
public sealed class SiteSsrServingTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static (SandboxSiteHead, byte[]) Answer(int status, params (string Name, string Value)[] headers) =>
        (new SandboxSiteHead(status, [.. headers.Select(h => new SandboxHeader(h.Name, h.Value))], false, "r-0123456789ab"), "ok"u8.ToArray());

    private async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin, HttpClient Client, string Project, string Deployment)> ReadyAsync(
        FakeExecutor executor, object? site = null)
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Shop", Cancel);
        await client.CreateSiteAsync(admin, project, "shop", site ?? new { name = "shop", framework = "nextjs" });
        var id = (await client.DeployAsync(admin, project, NextSource(), "shop", "?promote=true")).GetProperty("id").GetString()!;
        await host.RunBuildsAsync();
        return (host, owner, admin, client, project, id);
    }

    [Fact]
    public async Task A_forward_sends_the_request_with_its_cookies_and_credentials_unread_and_only_three_forwarded_headers_of_its_own()
    {
        var executor = new FakeExecutor
        {
            SiteBehavior = (_, _) => Task.FromResult(Answer(201, ("Set-Cookie", "a=1; Path=/"), ("Set-Cookie", "__Host-orvano_session=x; Path=/; Secure"),
                ("Set-Cookie", "b=1; Domain=test.localhost"), ("Set-Cookie", "c=1; Domain=shop.sites.test.localhost"), ("Alt-Svc", "h3=\":443\""),
                ("Content-Security-Policy", "default-src 'self'"), ("Referrer-Policy", "no-referrer"))),
        };
        var (host, _, _, client, _, id) = await ReadyAsync(executor);
        await using var _h = host;
        using var _c = client;

        using var request = OnSite(HttpMethod.Post, "shop", "/api/cart?x=1&y=%2F");
        request.Headers.Add("Cookie", "session=abc");
        request.Headers.Add("Authorization", "Bearer ork_planted");
        request.Headers.Add("Connection", "X-Drop-Me");
        request.Headers.Add("X-Drop-Me", "1");
        request.Headers.Add("X-Forwarded-For", "6.6.6.6");
        request.Headers.Add("Forwarded", "for=6.6.6.6");
        request.Headers.Add("X-Custom", "kept");
        request.Content = new StringContent("{\"qty\":2}", Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, Cancel);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(["a=1; Path=/", "c=1; Domain=shop.sites.test.localhost"], response.Headers.GetValues("Set-Cookie"));
        Assert.False(response.Headers.Contains("Alt-Svc"));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.Equal("default-src 'self'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.False(response.Headers.Contains("X-Robots-Tag"));

        var (sent, body) = Assert.Single(executor.SiteRequests);
        Assert.Equal("{\"qty\":2}", Encoding.UTF8.GetString(body));
        Assert.Equal("POST", sent.Request.Method);
        Assert.Equal("/api/cart", sent.Request.Path);
        Assert.Equal("x=1&y=%2F", sent.Request.Query);
        var names = sent.Request.Headers.Select(h => h.Name.ToLowerInvariant()).ToList();
        Assert.Contains(sent.Request.Headers, h => h.Name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) && h.Value == "session=abc");
        Assert.Contains(sent.Request.Headers, h => h.Name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) && h.Value == "Bearer ork_planted");
        Assert.Contains(sent.Request.Headers, h => h.Name.Equals("X-Custom", StringComparison.OrdinalIgnoreCase) && h.Value == "kept");
        Assert.DoesNotContain("x-drop-me", names);
        Assert.DoesNotContain("connection", names);
        Assert.DoesNotContain("forwarded", names);
        Assert.Equal("shop.sites.test.localhost", Assert.Single(sent.Request.Headers, h => h.Name == "X-Forwarded-Host").Value);
        Assert.Equal("http", Assert.Single(sent.Request.Headers, h => h.Name == "X-Forwarded-Proto").Value);
        // One address, the one stage 2 settled on: never the chain the client sent.
        Assert.DoesNotContain(",", Assert.Single(sent.Request.Headers, h => h.Name == "X-Forwarded-For").Value, StringComparison.Ordinal);

        // A preview address says noindex, and the warm key names it.
        using var preview = await client.SiteGetAsync(PreviewLabel(id, "shop"));
        Assert.Equal("noindex", Assert.Single(preview.Headers.GetValues("X-Robots-Tag")));
        Assert.Equal($"{id}:preview", executor.SiteRequests.Last().Request.Key);
    }

    [Fact]
    public async Task Refusals_and_executor_failures_answer_plain_text_with_the_right_status()
    {
        var failure = (Problem?)null;
        var executor = new FakeExecutor
        {
            SiteBehavior = (_, _) => failure is { } p ? throw new ExecutorProblemException(p) : Task.FromResult(Answer(200)),
        };
        var (host, _, _, client, _, _) = await ReadyAsync(executor);
        await using var _h = host;
        using var _c = client;

        async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path = "/", Action<HttpRequestMessage>? change = null)
        {
            var request = OnSite(method, "shop", path);
            change?.Invoke(request);
            return await client.SendAsync(request, Cancel);
        }

        var trace = await SendAsync(HttpMethod.Trace);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, trace.StatusCode);
        Assert.Contains("POST", trace.Content.Headers.Allow);
        Assert.Equal(HttpStatusCode.RequestUriTooLong, (await SendAsync(HttpMethod.Get, "/" + new string('a', 9000))).StatusCode);
        Assert.Equal(HttpStatusCode.RequestHeaderFieldsTooLarge,
            (await SendAsync(HttpMethod.Get, change: r => r.Headers.Add("X-Big", new string('b', 40 * 1024)))).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await SendAsync(HttpMethod.Post, change: r =>
        {
            r.Content = new ByteArrayContent(new byte[11 * 1024 * 1024]);
        })).StatusCode);
        Assert.Empty(executor.SiteRequests);

        foreach (var (code, status, retry) in new (string, HttpStatusCode, string?)[]
        {
            ("sandbox.busy", HttpStatusCode.ServiceUnavailable, "2"),
            ("sandbox.docker_unavailable", HttpStatusCode.ServiceUnavailable, "10"),
            ("sandbox.timeout", HttpStatusCode.GatewayTimeout, null),
            ("sandbox.crashed", HttpStatusCode.BadGateway, null),
            ("sandbox.out_of_memory", HttpStatusCode.BadGateway, null),
            ("sandbox.start_failed", HttpStatusCode.BadGateway, null),
        })
        {
            failure = new Problem("about:blank", "Problem", 503, code, "planted detail", "hint", "/docs", RequestId.New(), null);
            using var answer = await SendAsync(HttpMethod.Get);
            Assert.Equal(status, answer.StatusCode);
            Assert.Equal("text/plain; charset=utf-8", answer.Content.Headers.ContentType!.ToString());
            Assert.DoesNotContain("planted", await answer.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
            Assert.Equal(retry, answer.Headers.RetryAfter?.ToString());
        }
    }

    /// <summary>The 82/83 seam: a Next.js site on a custom domain forwards with the domain as its host (spec 0083, AC-9).</summary>
    // covers: AC-8
    [Fact]
    public async Task A_custom_domain_forwards_with_its_own_host_without_the_marker_and_keeps_only_its_own_cookies()
    {
        var executor = new FakeExecutor
        {
            SiteBehavior = (_, _) => Task.FromResult(Answer(200, ("Set-Cookie", "a=1; Path=/"), ("Set-Cookie", "b=1; Domain=shop.example.test"),
                ("Set-Cookie", "c=1; Domain=shop.sites.test.localhost"))),
        };
        var (host, _, admin, client, project, _) = await ReadyAsync(executor);
        await using var _h = host;
        using var _c = client;
        var dns = (FakeDomainDns)host.Services.GetRequiredService<Orvano.Modules.Sites.Domains.IDomainDns>();
        dns.PublishFor(await client.AddDomainAsync(admin, project, "shop.example.test", new { site = "shop" }));
        await client.VerifyDomainAsync(admin, project, "shop.example.test");

        using var response = await client.SendAsync(DomainsTestSupport.OnDomain(HttpMethod.Get, "shop.example.test", "/cart"), Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["a=1; Path=/", "b=1; Domain=shop.example.test"], response.Headers.GetValues("Set-Cookie"));
        var (sent, _) = Assert.Single(executor.SiteRequests);
        Assert.Equal("/cart", sent.Request.Path);
        Assert.Equal("shop.example.test", sent.Request.Host);
        Assert.Equal("shop.example.test", Assert.Single(sent.Request.Headers, h => h.Name == "X-Forwarded-Host").Value);
        Assert.DoesNotContain(sent.Request.Headers, h => h.Name.Equals(Orvano.Modules.Sites.Domains.DomainServer.MarkerHeader, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_missing_image_is_forgotten_and_tried_once_more()
    {
        var calls = 0;
        var executor = new FakeExecutor
        {
            SiteBehavior = (_, _) => ++calls == 1
                ? throw new ExecutorProblemException(new Problem("about:blank", "Problem", 404, SandboxErrors.ImageNotFound.Code, "x", "h", "/d", RequestId.New(), null))
                : Task.FromResult(Answer(200)),
        };
        var (host, _, _, client, _, _) = await ReadyAsync(executor);
        await using var _h = host;
        using var _c = client;

        Assert.Equal(HttpStatusCode.OK, (await client.SiteGetAsync("shop")).StatusCode);
        Assert.Equal(2, executor.SiteRequests.Count);
    }

    private static ExecutorProblemException NoImage() =>
        new(new Problem("about:blank", "Problem", 404, SandboxErrors.ImageNotFound.Code, "x", "h", "/d", RequestId.New(), null));

    [Fact]
    public async Task A_second_try_never_reaches_a_site_of_another_project()
    {
        Func<Task>? between = null;
        var executor = new FakeExecutor
        {
            SiteBehavior = async (_, _) =>
            {
                if (between is not { } change)
                {
                    return Answer(200);
                }

                between = null;
                await change();
                throw NoImage();
            },
        };
        var (host, owner, admin, client, project, _) = await ReadyAsync(executor);
        await using var _h = host;
        using var _c = client;
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/secrets", admin, project, new { name = "FIRST_KEY", value = "sk_first" }), Cancel),
            HttpStatusCode.OK, Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        await client.CreateNextSiteAsync(admin, other, "shop-two");
        await client.DeployAsync(admin, other, NextSource(), "shop-two", "?promote=true");
        await host.RunBuildsAsync();
        between = async () =>
        {
            // The first project's site goes, and the other project's holds its name before the second try looks it up.
            using var deleted = await client.SendAsync(Sites(HttpMethod.Delete, "/shop", admin, project), Cancel);
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            await ExecuteAsync(owner, "UPDATE sites.sites SET name = 'shop' WHERE name = 'shop-two'", Cancel);
        };

        Assert.Equal(HttpStatusCode.BadGateway, (await client.SiteGetAsync("shop")).StatusCode);
        Assert.Equal(project, Assert.Single(executor.SiteRequests).Request.ProjectId);

        Assert.Equal(HttpStatusCode.OK, (await client.SiteGetAsync("shop")).StatusCode);
        var sent = executor.SiteRequests.Last().Request;
        Assert.Equal(other, sent.ProjectId);
        Assert.DoesNotContain("FIRST_KEY", sent.Env!.Keys);
    }

    [Fact]
    public async Task A_second_try_runs_the_new_deployment_with_its_own_environment()
    {
        Func<Task>? between = null;
        var executor = new FakeExecutor
        {
            SiteBehavior = async (_, _) =>
            {
                if (between is not { } change)
                {
                    return Answer(200);
                }

                between = null;
                await change();
                throw NoImage();
            },
        };
        var (host, _, admin, client, project, first) = await ReadyAsync(executor);
        await using var _h = host;
        using var _c = client;
        var second = (await client.DeployAsync(admin, project, NextSource(), "shop")).GetProperty("id").GetString()!;
        await host.RunBuildsAsync();
        between = async () => await JsonAsync(await client.SendAsync(Sites(HttpMethod.Post, $"/shop/deployments/{second}/promote", admin, project), Cancel),
            HttpStatusCode.OK, Cancel);

        Assert.Equal(HttpStatusCode.OK, (await client.SiteGetAsync("shop")).StatusCode);

        var requests = executor.SiteRequests.Select(r => r.Request).ToArray();
        Assert.Equal([$"{first}:production", $"{second}:production"], requests.Select(r => r.Key));
        Assert.Equal([first, second], requests.Select(r => r.Env!["ORVANO_DEPLOYMENT"]));
    }

    [Fact]
    public async Task A_205_from_a_site_loses_its_body()
    {
        var (host, _, _, client, _, _) = await ReadyAsync(new FakeExecutor { SiteBehavior = (_, _) => Task.FromResult(Answer(205)) });
        await using var _h = host;
        using var _c = client;

        using var response = await client.SendAsync(OnSite(HttpMethod.Get, "shop", "/reset"), Cancel);

        Assert.Equal(HttpStatusCode.ResetContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(Cancel));
    }

    [Fact]
    public async Task The_env_holds_the_address_map_then_the_secrets_then_orvano_names_and_leaves_reserved_names_out_with_one_notice()
    {
        var executor = new FakeExecutor();
        var (host, _, admin, client, project, id) = await ReadyAsync(executor, new
        {
            name = "shop",
            framework = "nextjs",
            env_production = Env(("API_BASE", "https://api.example.com"), ("SHARED", "from env"), ("NODE_OPTIONS", "--inspect")),
            env_preview = Env(("API_BASE", "https://staging.example.com")),
        });
        await using var _h = host;
        using var _c = client;
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/secrets", admin, project, new { name = "SHARED", value = "sk_test_secret" }), Cancel),
            HttpStatusCode.OK, Cancel);

        await client.SiteGetAsync("shop");
        await client.SiteGetAsync("shop");
        await client.SiteGetAsync(PreviewLabel(id, "shop"));
        var requests = executor.SiteRequests.ToArray();
        var production = requests[0].Request.Env!;
        Assert.Equal("https://api.example.com", production["API_BASE"]);
        Assert.Equal("sk_test_secret", production["SHARED"]);
        Assert.False(production.ContainsKey("NODE_OPTIONS"));
        Assert.Equal("production", production["ORVANO_ENVIRONMENT"]);
        Assert.Equal("http://orvano.internal", production["ORVANO_API_URL"]);
        var preview = requests[2].Request.Env!;
        Assert.Equal("https://staging.example.com", preview["API_BASE"]);
        Assert.Equal("preview", preview["ORVANO_ENVIRONMENT"]);
        Assert.Equal(512, requests[0].Request.Limits.MemoryMb);

        await host.FlushLogsAsync();
        var notice = Assert.Single(await client.SearchLogsAsync(admin, project, "service=sites&level=warn"));
        Assert.Contains("NODE_OPTIONS", notice.Text("message"), StringComparison.Ordinal);
        Assert.DoesNotContain("--inspect", notice.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_pump_writes_instance_lines_lifecycle_and_drops_to_the_log_stream_and_drops_lines_of_deleted_deployments()
    {
        var executor = new FakeExecutor();
        var (host, _, admin, client, project, id) = await ReadyAsync(executor);
        await using var _h = host;
        using var _c = client;
        var at = DateTimeOffset.UtcNow;
        executor.SiteLogs.Enqueue(new SandboxSiteLogs(
        [
            new(at, project, $"{id}:production", "r-0123456789ab", "started", "instance r-0123456789ab started in 812 ms"),
            new(at.AddMilliseconds(1), project, $"{id}:production", "r-0123456789ab", "stdout", "rendered /products"),
            new(at.AddMilliseconds(2), project, $"{id}:production", "r-0123456789ab", "stderr", "warning: slow"),
            new(at.AddMilliseconds(3), project, $"{id}:preview", "r-0123456789ab", "stopped", "instance r-0123456789ab stopped: out_of_memory", "out_of_memory"),
            new(at, project, $"sdp_{Guid.CreateVersion7():N}:production", "r-0123456789ab", "stdout", "a deleted deployment"),
            new(at, project, "not a key", "r-0123456789ab", "stdout", "bad key"),
        ], [new SandboxSiteLogDrop(project, 7)]));

        Assert.False(await host.Services.GetRequiredService<SiteLogPump>().DrainOnceAsync(Cancel));
        await host.FlushLogsAsync();
        var entries = await client.SearchLogsAsync(admin, project, "service=sites&order=asc");
        Assert.Equivalent(
        new[]
        {
            "info build of deployment " + id,
            "info instance r-0123456789ab started in 812 ms",
            "info rendered /products",
            "warn warning: slow",
            "error instance r-0123456789ab stopped: out_of_memory",
            "warn 7 lines of site output dropped",
        }, entries.Select(e => e.Text("level") + " " + (e.Text("message")!.StartsWith("build of", StringComparison.Ordinal)
            ? "build of deployment " + id : e.Text("message"))).ToArray());
        var line = entries.Single(e => e.Text("message") == "rendered /products");
        Assert.Equal("stdout", line.Text("stream"));
        Assert.Equal("shop", line.GetProperty("fields").GetProperty("site").GetString());
        Assert.Equal(id, line.GetProperty("fields").GetProperty("deployment").GetString());
        Assert.Equal("production", line.GetProperty("fields").GetProperty("environment").GetString());
        Assert.Equal("preview", entries.Single(e => e.Text("level") == "error").GetProperty("fields").GetProperty("environment").GetString());
    }

    [Fact]
    public async Task A_failed_lookup_keeps_the_rest_of_the_batch_for_the_next_drain()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin, client, project, known) = await ReadyAsync(executor);
        await using var _h = host;
        using var _c = client;
        var unseen = (await client.DeployAsync(admin, project, NextSource(), "shop")).GetProperty("id").GetString()!;
        await host.RunBuildsAsync();
        var pump = host.Services.GetRequiredService<SiteLogPump>();
        var at = DateTimeOffset.UtcNow;
        SandboxSiteLogLine Line(string deployment, int n) =>
            new(at.AddMilliseconds(n), project, $"{deployment}:production", "r-0123456789ab", "stdout", $"line {n}");
        executor.SiteLogs.Enqueue(new SandboxSiteLogs([Line(known, 0)], []));
        await pump.DrainOnceAsync(Cancel);

        // The first line's site is remembered, the second's has to be looked up while the database cannot answer.
        executor.SiteLogs.Enqueue(new SandboxSiteLogs([Line(known, 1), Line(unseen, 2), Line(known, 3)], [new SandboxSiteLogDrop(project, 5)]));
        executor.SiteLogs.Enqueue(new SandboxSiteLogs([Line(known, 4)], []));
        await ExecuteAsync(owner, "ALTER TABLE sites.deployments RENAME TO deployments_away", Cancel);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => pump.DrainOnceAsync(Cancel));
        await ExecuteAsync(owner, "ALTER TABLE sites.deployments_away RENAME TO deployments", Cancel);

        Assert.True(await pump.DrainOnceAsync(Cancel)); // what was left goes first, and more may be waiting
        Assert.False(await pump.DrainOnceAsync(Cancel));
        await host.FlushLogsAsync();
        var messages = (await client.SearchLogsAsync(admin, project, "service=sites&order=asc")).Select(e => e.Text("message")!).ToList();
        Assert.Equal(["line 0", "line 1", "line 2", "line 3", "line 4"], messages.Where(m => m.StartsWith("line ", StringComparison.Ordinal)));
        Assert.Single(messages, "5 lines of site output dropped");
    }

    [Fact]
    public async Task An_executor_that_cannot_be_reached_leaves_the_host_running()
    {
        // CI saw a connect timeout escape the loop as a TaskCanceledException, which stopped the whole host (StopHost).
        var executor = new FakeExecutor();
        executor.SiteLogFailures.Enqueue(new TaskCanceledException("The operation was canceled.",
            new TimeoutException("A connection could not be established within the configured ConnectTimeout.", new SocketException(11))));
        var (host, _, _) = await StartAsync(postgres, Cancel, configure: services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IExecutorClient>(executor));
            services.AddHostedService<SiteLogPumpHost>();
        });
        await using var _h = host;
        using var client = host.Client();

        await PipelineTestHost.WaitUntilAsync(() => host.Logs.Entries.Any(e => e.Message.Contains("cannot drain the executor (TaskCanceledException)", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(30), "the pump's warning");
        await Task.Delay(TimeSpan.FromMilliseconds(200), Cancel);

        Assert.False(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
        var loop = host.Services.GetServices<IHostedService>().OfType<SiteLogPumpHost>().Single();
        Assert.False(loop.ExecuteTask!.IsCompleted);
        using var health = await client.GetAsync("/healthz", Cancel);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Fact]
    public async Task The_site_log_loop_survives_every_kind_of_drain_failure_warns_once_and_drains_again_and_test_hosts_leave_it_out()
    {
        var executor = new FakeExecutor();
        var (host, _, _) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        Assert.Empty(host.Services.GetServices<IHostedService>().OfType<SiteLogPumpHost>()); // test hosts leave the loop out
        Exception[] failures =
        [
            new TaskCanceledException("canceled", new TimeoutException("connect")),
            new HttpRequestException("refused", new SocketException(111)),
            new ExecutorUnavailableException("down"),
            new OperationCanceledException(),
            new InvalidOperationException("a bug"),
        ];
        foreach (var failure in failures)
        {
            executor.SiteLogFailures.Enqueue(failure);
        }

        var clock = new TimerClock();
        var services = host.Services;
        using var loop = new SiteLogPumpHost(services.GetRequiredService<SiteLogPump>(), services.GetRequiredService<IOptions<ExecutorOptions>>(),
            services.GetRequiredService<IOptions<SitesOptions>>(), clock, services.GetRequiredService<ILogger<SiteLogPumpHost>>());
        await loop.StartAsync(Cancel);

        // Each failure waits the backoff on the clock; moving it on lets the next drain run, until one succeeds.
        await PipelineTestHost.WaitUntilAsync(() =>
        {
            Assert.False(loop.ExecuteTask!.IsCompleted, "the loop ended");
            clock.Advance(SiteLogPumpHost.Backoff);
            return executor.SiteLogDrains > failures.Length;
        }, TimeSpan.FromSeconds(30), "a drain after every failure");

        Assert.False(loop.ExecuteTask!.IsCompleted);
        await loop.StopAsync(Cancel);
        Assert.True(loop.ExecuteTask.IsCompletedSuccessfully);
        Assert.False(services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);

        var messages = host.Logs.Entries.Where(e => e.Category.EndsWith(nameof(SiteLogPumpHost), StringComparison.Ordinal)).ToList();
        Assert.Single(messages, e => e.Level == LogLevel.Warning);
        Assert.Contains("(TaskCanceledException)", messages.Single(e => e.Level == LogLevel.Warning).Message, StringComparison.Ordinal);
        Assert.Single(messages, e => e.Message.Contains("drains the executor again", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, e => e.Message.Contains("a bug", StringComparison.Ordinal) || e.Exception is not null);
    }
}
