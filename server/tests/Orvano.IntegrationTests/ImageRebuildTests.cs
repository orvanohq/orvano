using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Executor;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CallTestSupport;
using static Orvano.IntegrationTests.DomainsTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0092, AC-18: after <c>instance.restored</c>, a function or Next.js image the executor no longer holds is built
/// again from the kept source, and calls answer <c>503</c> <c>*.rebuilding</c> with <c>Retry-After: 30</c> meanwhile.
/// AC-5: the Functions and Sites jobs that delete file bytes wait while a backup holds the fence.
/// </summary>
public sealed class ImageRebuildTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] Consumers = ["functions_restore", "sites_restore"];

    // Each new consumer's bookmark starts at the log's end on its first round, so run them before the event.
    private static async Task StartConsumersAsync(OrvanoAppFactory host)
    {
        foreach (var consumer in Consumers)
        {
            await host.Consumers().RunConsumerOnceAsync(consumer, Cancel);
        }
    }

    // Writes instance.restored with its audit row, relays it and runs both consumers and the walks they queue.
    private static async Task RestoredAsync(OrvanoAppFactory host)
    {
        await using (var scope = host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
            await using var connection = await scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
            await using var transaction = await connection.BeginTransactionAsync(Cancel);
            var now = TimeProvider.System.GetUtcNow();
            var backup = BackupId.New();
            await scope.ServiceProvider.GetRequiredService<IOutboxWriter>().WriteAsync(connection, transaction, InstanceRestored.Definition, null, null, null,
                new InstanceRestored(backup, null, "0.3.0-dev", "0.3.0-dev"), now, Cancel);
            await scope.ServiceProvider.GetRequiredService<IAuditWriter>().WriteAsync(connection, transaction,
                new AuditEntry(InstanceRestored.Type, "backup", backup.ToString(), null, null, null, now), Cancel);
            await transaction.CommitAsync(Cancel);
        }

        await host.Relay().RelayOnceAsync(Cancel);
        foreach (var consumer in Consumers)
        {
            await host.Consumers().RunConsumerOnceAsync(consumer, Cancel);
        }

        await host.Jobs().RunJobsOnceAsync(Cancel);
    }

    private static Task<List<string>> QueuedKindsAsync(string superuser, string kind) =>
        ColumnAsync(superuser, "SELECT kind FROM core.jobs WHERE kind = $1 AND state = 'queued'", Cancel, kind);

    private static async Task<List<JsonElement>> PayloadsAsync(string superuser, string type) =>
        [.. (await ColumnAsync(superuser, "SELECT payload::text FROM core.outbox_events WHERE type = $1 ORDER BY seq", Cancel, type))
            .Select(text => JsonDocument.Parse(text).RootElement.Clone())];

    private static Task<List<string>> AuditDiffsAsync(string superuser, string action) =>
        ColumnAsync(superuser, "SELECT target_type || ' ' || target_id || ' ' || diff::text FROM core.audit_events WHERE action = $1 ORDER BY occurred_at", Cancel, action);

    private static async Task<(string ImageId, bool Queued)> ActiveBuildAsync(string superuser) =>
        (await ScalarAsync<string>(superuser, """
            SELECT b.image_id || '|' || (b.rebuild_queued_at IS NOT NULL)::text
              FROM functions.builds b JOIN functions.deployments d ON d.build_id = b.id AND d.active
            """, Cancel))!.Split('|') is [var image, var queued]
            ? (image, queued == "true")
            : throw new InvalidOperationException("no active build");

    // The build ID as the API and the executor name it.
    private static async Task<string> BuildIdAsync(HttpClient client, TestSession admin, string project)
    {
        var builds = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello/builds", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        return builds.GetProperty("data")[0].GetProperty("id").GetString()!;
    }

    private static Task<List<string>> EventTypesAsync(string superuser) =>
        ColumnAsync(superuser, "SELECT type FROM core.outbox_events ORDER BY seq", Cancel);

    // Sends a change and answers its body, or the body a dry run says it would have.
    private static async Task<JsonElement> ChangeAsync(HttpClient client, HttpRequestMessage request, bool dryRun, HttpStatusCode status = HttpStatusCode.OK)
    {
        if (!dryRun)
        {
            return await JsonAsync(await client.SendAsync(request, Cancel), status, Cancel);
        }

        request.Headers.Add("Orvano-Dry-Run", "true");
        var answer = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(answer.GetProperty("dry_run").GetBoolean());
        return answer.GetProperty("result");
    }

    // A host whose DNS the test controls and whose executor answers the image error for each deployment in MissingImages.
    private async Task<(OrvanoAppFactory Host, string Superuser, TestSession Admin, FakeExecutor Executor, FakeDomainDns Dns)> StartWithDomainsAndExecutorAsync()
    {
        var executor = new FakeExecutor();
        executor.SiteBehavior = (request, _) => executor.MissingImages.Keys.Any(id => request.Key.StartsWith(id, StringComparison.Ordinal))
            ? throw new ExecutorProblemException(new Problem("about:blank", "Problem", 404, SandboxErrors.ImageNotFound.Code, "x", "h", "/d", RequestId.New(), null))
            : Task.FromResult((new SandboxSiteHead(200, [new SandboxHeader("Content-Type", "text/plain")], false, "r-0123456789ab"), "ssr"u8.ToArray()));
        var dns = new FakeDomainDns();
        var (host, owner, admin) = await StartWithDomainsAsync(postgres, dns,
            configure: services => services.Replace(ServiceDescriptor.Singleton<IExecutorClient>(executor)));
        return (host, postgres.SuperuserFor(owner), admin, executor, dns);
    }

    // Three ready Next.js deployments of the site 'shop', the last one in production.
    private static async Task<(string First, string Second, string Production)> ThreeDeploymentsAsync(OrvanoAppFactory host, HttpClient client, TestSession admin, string project)
    {
        await client.CreateNextSiteAsync(admin, project);
        var ids = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add((await client.DeployAsync(admin, project, NextSource(), "shop", i == 2 ? "?promote=true" : "")).GetProperty("id").GetString()!);
            await host.RunBuildsAsync();
        }

        return (ids[0], ids[1], ids[2]);
    }

    private static async Task RebuildingAsync(HttpClient client, string domain)
    {
        using var response = await client.SendAsync(OnDomain(HttpMethod.Get, domain), Cancel);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(30), response.Headers.RetryAfter?.Delta);
        Assert.Contains("site.rebuilding", await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    // Runs the queued rebuild: the deployment gets its new image, and the domain answers with it.
    private static async Task RebuiltAsync(OrvanoAppFactory host, HttpClient client, string superuser, FakeExecutor executor, string deployment, string domain)
    {
        executor.Behavior = _ => Task.FromResult(FakeExecutor.Succeeded("sha256:rebuilt-site"));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        executor.MissingImages.Clear();
        var payload = Assert.Single(await PayloadsAsync(superuser, SiteDeploymentRebuilt.Type), p => p.GetProperty("deployment_id").GetString() == deployment);
        Assert.True(payload.GetProperty("rebuilt").GetBoolean());
        Assert.Equal((HttpStatusCode.OK, "ssr"), await client.DomainTextAsync(domain));
        Assert.Equal("sha256:rebuilt-site", executor.SiteRequests.Last().Request.ImageId);
    }

    [Fact]
    public async Task A_missing_function_image_is_rebuilt_and_calls_answer_503_rebuilding_until_then()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Restored", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        var build = await BuildIdAsync(client, admin, project);

        // The succeeded build keeps its source for a rebuild.
        Assert.Single(host.SourceFiles());
        await StartConsumersAsync(host);
        executor.MissingImages[build] = true;
        await RestoredAsync(host);

        Assert.Contains(build, executor.ImageChecks);
        Assert.Equal(["functions.rebuild_image"], await QueuedKindsAsync(superuser, "functions.rebuild_image"));
        Assert.True(await ScalarAsync<bool>(superuser, "SELECT rebuild_queued_at IS NOT NULL FROM functions.builds", Cancel));

        // While the rebuild is queued, /fn and function.invoke answer 503 function.rebuilding with Retry-After: 30.
        using (var response = await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel))
        {
            Assert.Equal("30", response.Headers.RetryAfter?.Delta?.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await ProblemAsync(response, HttpStatusCode.ServiceUnavailable, "function.rebuilding");
        }

        using (var response = await client.SendAsync(UserTestSupport.Anonymous(HttpMethod.Post, "/v1/functions/hello/invoke", project, new { method = "GET", path = "/" }), Cancel))
        {
            Assert.Equal(TimeSpan.FromSeconds(30), response.Headers.RetryAfter?.Delta);
            await ProblemAsync(response, HttpStatusCode.ServiceUnavailable, "function.rebuilding");
        }

        Assert.Empty(executor.Invocations);

        executor.Behavior = _ => Task.FromResult(FakeExecutor.Succeeded("sha256:rebuilt", "sha256:base2"));
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(2, executor.Builds.Count);
        var rebuild = executor.Builds.Last();
        var first = executor.Builds.First();
        Assert.Equal(first.Spec, rebuild.Spec);
        Assert.Equal(first.Source, rebuild.Source);
        var (image, queued) = await ActiveBuildAsync(superuser);
        Assert.Equal("sha256:rebuilt", image);
        Assert.False(queued);
        Assert.Equal("sha256:base2", await ScalarAsync<string>(superuser, "SELECT base_image_id FROM functions.builds", Cancel));
        var payload = Assert.Single(await PayloadsAsync(superuser, FunctionBuildRebuilt.Type));
        Assert.Equal(build, payload.GetProperty("build_id").GetString());
        Assert.Equal("hello", payload.GetProperty("function").GetString());
        Assert.True(payload.GetProperty("rebuilt").GetBoolean());
        var audit = Assert.Single(await AuditDiffsAsync(superuser, FunctionBuildRebuilt.Type));
        Assert.StartsWith($"function_build {build} ", audit, StringComparison.Ordinal);
        Assert.Contains("\"rebuilt\": true", audit, StringComparison.Ordinal);

        using (var response = await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal("sha256:rebuilt", Assert.Single(executor.Invocations).ImageId);
    }

    [Fact]
    public async Task An_image_that_still_exists_is_left_alone()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Intact", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        var build = await BuildIdAsync(client, admin, project);
        await StartConsumersAsync(host);

        await RestoredAsync(host);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal([build], executor.ImageChecks);
        Assert.Single(executor.Builds);
        Assert.Empty(await QueuedKindsAsync(superuser, "functions.rebuild_image"));
        Assert.Empty(await PayloadsAsync(superuser, FunctionBuildRebuilt.Type));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_missing_source_ends_the_rebuild_with_rebuilt_false_and_source_missing()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Sourceless", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        var build = await BuildIdAsync(client, admin, project);
        File.Delete(Path.Combine(host.FunctionsRoot, Assert.Single(host.SourceFiles())));
        await StartConsumersAsync(host);
        executor.MissingImages[build] = true;

        await RestoredAsync(host);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Single(executor.Builds);
        var payload = Assert.Single(await PayloadsAsync(superuser, FunctionBuildRebuilt.Type));
        Assert.False(payload.GetProperty("rebuilt").GetBoolean());
        Assert.Equal("source_missing", payload.GetProperty("failure_reason").GetString());
        Assert.Contains("\"failure_reason\": \"source_missing\"", Assert.Single(await AuditDiffsAsync(superuser, FunctionBuildRebuilt.Type)), StringComparison.Ordinal);
        var (image, queued) = await ActiveBuildAsync(superuser);
        Assert.Equal("sha256:built", image);
        Assert.False(queued);
    }

    [Fact]
    public async Task A_missing_nextjs_image_is_rebuilt_and_the_site_answers_503_rebuilding_until_then()
    {
        var imageMissing = true;
        var executor = new FakeExecutor();
        executor.SiteBehavior = (_, _) => imageMissing
            ? throw new ExecutorProblemException(new Problem("about:blank", "Problem", 404, SandboxErrors.ImageNotFound.Code, "x", "h", "/d", RequestId.New(), null))
            : Task.FromResult((new SandboxSiteHead(200, [new SandboxHeader("Content-Type", "text/plain")], false, "r-0123456789ab"), "ssr"u8.ToArray()));
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Shop", Cancel);
        await client.CreateNextSiteAsync(admin, project);
        var deployment = (await client.DeployAsync(admin, project, NextSource(), "shop", "?promote=true")).GetProperty("id").GetString()!;
        await host.RunBuildsAsync();
        Assert.Equal("ready", (await client.SiteDeploymentAsync(admin, project, deployment)).GetProperty("status").GetString());

        // The ready deployment keeps its source tar for a rebuild.
        Assert.Single(Directory.EnumerateFiles(host.SitesRoot, "*.tar", SearchOption.AllDirectories));
        await StartConsumersAsync(host);
        executor.MissingImages[deployment] = true;
        await RestoredAsync(host);

        Assert.Contains(deployment, executor.ImageChecks);
        Assert.Equal(["sites.rebuild_image"], await QueuedKindsAsync(superuser, "sites.rebuild_image"));
        using (var response = await client.SiteGetAsync("shop"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(30), response.Headers.RetryAfter?.Delta);
            Assert.Contains("site.rebuilding", await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        }

        executor.Behavior = _ => Task.FromResult(FakeExecutor.Succeeded("sha256:rebuilt-site"));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        imageMissing = false;

        Assert.Equal(2, executor.Builds.Count);
        Assert.Equal(executor.Builds.First().Spec, executor.Builds.Last().Spec);
        Assert.Equal("sha256:rebuilt-site|false", await ScalarAsync<string>(superuser,
            "SELECT image_id || '|' || (rebuild_queued_at IS NOT NULL)::text FROM sites.deployments", Cancel));
        var payload = Assert.Single(await PayloadsAsync(superuser, SiteDeploymentRebuilt.Type));
        Assert.Equal(deployment, payload.GetProperty("deployment_id").GetString());
        Assert.Equal("shop", payload.GetProperty("site").GetString());
        Assert.True(payload.GetProperty("rebuilt").GetBoolean());
        Assert.StartsWith($"site_deployment {deployment} ", Assert.Single(await AuditDiffsAsync(superuser, SiteDeploymentRebuilt.Type)), StringComparison.Ordinal);

        var (status, _) = await client.SiteTextAsync("shop");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("sha256:rebuilt-site", executor.SiteRequests.Last().Request.ImageId);
    }

    [Fact]
    public async Task A_function_rebuild_waits_while_an_earlier_try_s_build_still_runs_then_takes_its_image()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Twice", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        var build = await BuildIdAsync(client, admin, project);
        await StartConsumersAsync(host);
        executor.MissingImages[build] = true;
        await RestoredAsync(host);

        // The executor still runs the build an earlier try started, so it has no image to take yet.
        executor.Behavior = FakeExecutor.Refuses(SandboxErrors.BuildExists);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Empty(await PayloadsAsync(superuser, FunctionBuildRebuilt.Type));
        Assert.Equal(["functions.rebuild_image"], await QueuedKindsAsync(superuser, "functions.rebuild_image"));
        Assert.True((await ActiveBuildAsync(superuser)).Queued);

        executor.MissingImages.Clear();
        await ExecuteAsync(superuser, "UPDATE core.jobs SET run_at = now() - interval '1 second' WHERE kind = 'functions.rebuild_image'", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.True(Assert.Single(await PayloadsAsync(superuser, FunctionBuildRebuilt.Type)).GetProperty("rebuilt").GetBoolean());
        Assert.False((await ActiveBuildAsync(superuser)).Queued);
    }

    [Fact]
    public async Task A_site_rebuild_waits_while_an_earlier_try_s_build_still_runs_then_takes_its_image()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Twice", Cancel);
        await client.CreateNextSiteAsync(admin, project);
        var deployment = (await client.DeployAsync(admin, project, NextSource(), "shop", "?promote=true")).GetProperty("id").GetString()!;
        await host.RunBuildsAsync();
        await StartConsumersAsync(host);
        executor.MissingImages[deployment] = true;
        await RestoredAsync(host);

        executor.Behavior = FakeExecutor.Refuses(SandboxErrors.BuildExists);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Empty(await PayloadsAsync(superuser, SiteDeploymentRebuilt.Type));
        Assert.Equal(["sites.rebuild_image"], await QueuedKindsAsync(superuser, "sites.rebuild_image"));

        executor.MissingImages.Clear();
        await ExecuteAsync(superuser, "UPDATE core.jobs SET run_at = now() - interval '1 second' WHERE kind = 'sites.rebuild_image'", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.True(Assert.Single(await PayloadsAsync(superuser, SiteDeploymentRebuilt.Type)).GetProperty("rebuilt").GetBoolean());
        Assert.False(await ScalarAsync<bool>(superuser, "SELECT rebuild_queued_at IS NOT NULL FROM sites.deployments", Cancel));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_function_rebuild_whose_job_is_gone_is_queued_again_after_a_day(bool byRestore)
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Stuck", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        await StartConsumersAsync(host);
        Task HealAsync() => byRestore ? RestoredAsync(host) : host.EnqueueJobAsync(Orvano.Modules.Functions.FunctionsJobs.Trim, Orvano.Infrastructure.Pipeline.NoPayload.Value, Cancel);

        // The mark of a rebuild that could not record its end: its job is gone.
        await ExecuteAsync(superuser, "UPDATE functions.builds SET rebuild_queued_at = now() - interval '23 hours'", Cancel);
        await HealAsync();
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Empty(await PayloadsAsync(superuser, FunctionBuildRebuilt.Type));
        using (var waiting = await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel))
        {
            await ProblemAsync(waiting, HttpStatusCode.ServiceUnavailable, "function.rebuilding");
        }

        await ExecuteAsync(superuser, "UPDATE functions.builds SET rebuild_queued_at = now() - interval '25 hours'", Cancel);
        await HealAsync();
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.True(Assert.Single(await PayloadsAsync(superuser, FunctionBuildRebuilt.Type)).GetProperty("rebuilt").GetBoolean());
        Assert.False((await ActiveBuildAsync(superuser)).Queued);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel)).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_site_rebuild_whose_job_is_gone_is_queued_again_after_a_day(bool byRestore)
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Stuck", Cancel);
        await client.CreateNextSiteAsync(admin, project);
        await client.DeployAsync(admin, project, NextSource(), "shop", "?promote=true");
        await host.RunBuildsAsync();
        await StartConsumersAsync(host);
        Task HealAsync() => byRestore ? RestoredAsync(host) : host.EnqueueJobAsync(Orvano.Modules.Sites.SitesJobs.Sweep, Orvano.Infrastructure.Pipeline.NoPayload.Value, Cancel);

        await ExecuteAsync(superuser, "UPDATE sites.deployments SET rebuild_queued_at = now() - interval '23 hours'", Cancel);
        await HealAsync();
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Empty(await PayloadsAsync(superuser, SiteDeploymentRebuilt.Type));

        await ExecuteAsync(superuser, "UPDATE sites.deployments SET rebuild_queued_at = now() - interval '25 hours'", Cancel);
        await HealAsync();
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.True(Assert.Single(await PayloadsAsync(superuser, SiteDeploymentRebuilt.Type)).GetProperty("rebuilt").GetBoolean());
        Assert.False(await ScalarAsync<bool>(superuser, "SELECT rebuild_queued_at IS NOT NULL FROM sites.deployments", Cancel));
    }

    [Fact]
    public async Task Activating_a_deployment_whose_image_is_gone_queues_its_rebuild_and_calls_answer_503_rebuilding_until_then()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Back", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        var old = await BuildIdAsync(client, admin, project);
        await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/builds?deploy=true", admin, project, content: SourceForm(NodeSource())), Cancel),
            HttpStatusCode.Created, Cancel);
        await host.RunBuildsAsync();
        var deployments = (await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello/deployments", admin, project), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(2, deployments.Count);
        var (newest, oldest) = (deployments[0].GetProperty("id").GetString()!, deployments[1].GetProperty("id").GetString()!);
        Assert.Equal(old, deployments[1].GetProperty("build_id").GetString());
        HttpRequestMessage Activate(string deployment) => Fn(HttpMethod.Post, $"/hello/deployments/{deployment}/activate", admin, project);

        // An executor that cannot be asked never stops a rollback, and an image that is there queues nothing.
        executor.ImageCheckFailure = new ExecutorUnavailableException("away");
        await JsonAsync(await client.SendAsync(Activate(oldest), Cancel), HttpStatusCode.OK, Cancel);
        executor.ImageCheckFailure = null;
        await JsonAsync(await client.SendAsync(Activate(newest), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Empty(await QueuedKindsAsync(superuser, "functions.rebuild_image"));

        executor.MissingImages[old] = true;
        using (var dry = Activate(oldest))
        {
            dry.Headers.Add("Orvano-Dry-Run", "true");
            await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        }

        Assert.Empty(await QueuedKindsAsync(superuser, "functions.rebuild_image"));
        await JsonAsync(await client.SendAsync(Activate(oldest), Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal(["functions.rebuild_image"], await QueuedKindsAsync(superuser, "functions.rebuild_image"));
        await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel), HttpStatusCode.ServiceUnavailable, "function.rebuilding");
        Assert.Empty(executor.Invocations);

        executor.Behavior = _ => Task.FromResult(FakeExecutor.Succeeded("sha256:rebuilt"));
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(("sha256:rebuilt", false), await ActiveBuildAsync(superuser));
        Assert.Equal(old, Assert.Single(await PayloadsAsync(superuser, FunctionBuildRebuilt.Type)).GetProperty("build_id").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_deployment_made_active_from_a_build_whose_image_is_gone_queues_its_rebuild()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Late", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var build = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
        await host.RunBuildsAsync();
        executor.MissingImages[build] = true;

        await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/deployments", admin, project, new { build }), Cancel), HttpStatusCode.Created, Cancel);

        Assert.Equal(["functions.rebuild_image"], await QueuedKindsAsync(superuser, "functions.rebuild_image"));
        Assert.True((await ActiveBuildAsync(superuser)).Queued);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Moving_a_site_to_a_deployment_whose_image_is_gone_queues_its_rebuild(bool promote)
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Shop", Cancel);
        await client.CreateNextSiteAsync(admin, project);
        var first = (await client.DeployAsync(admin, project, NextSource(), "shop", "?promote=true")).GetProperty("id").GetString()!;
        await host.RunBuildsAsync();
        await client.DeployAsync(admin, project, NextSource(), "shop", "?promote=true");
        await host.RunBuildsAsync();
        executor.MissingImages[first] = true;

        var path = promote ? $"/shop/deployments/{first}/promote" : "/shop/rollback";
        var site = await JsonAsync(await client.SendAsync(Sites(HttpMethod.Post, path, admin, project), Cancel), HttpStatusCode.OK, Cancel);

        Assert.Contains(first, site.ToString(), StringComparison.Ordinal);
        Assert.Equal(["sites.rebuild_image"], await QueuedKindsAsync(superuser, "sites.rebuild_image"));
        Assert.Equal(1L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM sites.deployments WHERE rebuild_queued_at IS NOT NULL", Cancel));

        await host.Jobs().RunJobsOnceAsync(Cancel);
        var payload = Assert.Single(await PayloadsAsync(superuser, SiteDeploymentRebuilt.Type));
        Assert.Equal(first, payload.GetProperty("deployment_id").GetString());
        Assert.True(payload.GetProperty("rebuilt").GetBoolean());
    }

    [Fact]
    public async Task Activating_the_active_deployment_again_queues_its_rebuild_only_when_its_image_is_gone()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Again", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        var build = await BuildIdAsync(client, admin, project);
        var active = (await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello/deployments", admin, project), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("data")[0];
        var before = await EventTypesAsync(superuser);
        async Task AgainAsync(bool dryRun = false)
        {
            var request = Fn(HttpMethod.Post, $"/hello/deployments/{active.GetProperty("id").GetString()}/activate", admin, project);
            Assert.Equal(active.ToString(), (await ChangeAsync(client, request, dryRun)).ToString());
        }

        // The image is there, the executor is away, or nothing may change: the answer alone.
        await AgainAsync();
        executor.MissingImages[build] = true;
        executor.ImageCheckFailure = new ExecutorUnavailableException("away");
        await AgainAsync();
        executor.ImageCheckFailure = null;
        await AgainAsync(dryRun: true);
        Assert.Empty(await QueuedKindsAsync(superuser, "functions.rebuild_image"));

        await AgainAsync();
        await AgainAsync();

        Assert.Equal(["functions.rebuild_image"], await QueuedKindsAsync(superuser, "functions.rebuild_image"));
        Assert.Equal(before, await EventTypesAsync(superuser));
        await ProblemAsync(await client.SendAsync(Call(HttpMethod.Get, project, "hello"), Cancel), HttpStatusCode.ServiceUnavailable, "function.rebuilding");
        executor.Behavior = _ => Task.FromResult(FakeExecutor.Succeeded("sha256:rebuilt"));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(("sha256:rebuilt", false), await ActiveBuildAsync(superuser));
        Assert.Equal([.. before, FunctionBuildRebuilt.Type], await EventTypesAsync(superuser));
    }

    [Fact]
    public async Task Promoting_the_production_deployment_again_queues_its_rebuild_only_when_its_image_is_gone()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Again", Cancel);
        await client.CreateNextSiteAsync(admin, project);
        var first = (await client.DeployAsync(admin, project, NextSource(), "shop", "?promote=true")).GetProperty("id").GetString()!;
        await host.RunBuildsAsync();
        await client.DeployAsync(admin, project, NextSource(), "shop", "?promote=true");
        await host.RunBuildsAsync();
        executor.MissingImages[first] = true;

        // The executor is away at the rollback, so it goes ahead and queues nothing.
        executor.ImageCheckFailure = new ExecutorUnavailableException("away");
        var site = await client.RollbackAsync(admin, project, "shop");
        Assert.Equal(first, site.GetProperty("production_deployment_id").GetString());
        var before = await EventTypesAsync(superuser);
        async Task AgainAsync(bool dryRun = false)
        {
            var request = Sites(HttpMethod.Post, $"/shop/deployments/{first}/promote", admin, project);
            Assert.Equal(site.ToString(), (await ChangeAsync(client, request, dryRun)).ToString());
        }

        await AgainAsync();
        executor.ImageCheckFailure = null;
        await AgainAsync(dryRun: true);
        executor.MissingImages.Clear();
        await AgainAsync();
        Assert.Empty(await QueuedKindsAsync(superuser, "sites.rebuild_image"));

        executor.MissingImages[first] = true;
        await AgainAsync();
        await AgainAsync();

        Assert.Equal(["sites.rebuild_image"], await QueuedKindsAsync(superuser, "sites.rebuild_image"));
        Assert.Equal(before, await EventTypesAsync(superuser));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(first, Assert.Single(await PayloadsAsync(superuser, SiteDeploymentRebuilt.Type)).GetProperty("deployment_id").GetString());
        Assert.Equal([.. before, SiteDeploymentRebuilt.Type], await EventTypesAsync(superuser));
    }

    [Fact]
    public async Task A_deployment_a_domain_is_pinned_to_gets_its_image_back_after_a_restore()
    {
        var (host, superuser, admin, executor, dns) = await StartWithDomainsAndExecutorAsync();
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Pinned", Cancel);
        var (pinned, unproven, _) = await ThreeDeploymentsAsync(host, client, admin, project);
        dns.PublishFor(await client.AddDomainAsync(admin, project, "shop.example.test", new { site = "shop", deployment_id = pinned }));
        Assert.True((await client.VerifyDomainAsync(admin, project, "shop.example.test")).GetProperty("active").GetBoolean());
        await client.AddDomainAsync(admin, project, "pending.example.test", new { site = "shop", deployment_id = unproven });
        await StartConsumersAsync(host);
        executor.ImageChecks.Clear();
        executor.MissingImages[pinned] = true;
        executor.MissingImages[unproven] = true;

        await RestoredAsync(host);

        // A domain not verified yet counts too: nothing asks for the image when it is verified later.
        Assert.Contains(pinned, executor.ImageChecks);
        Assert.Contains(unproven, executor.ImageChecks);
        Assert.Equal(["sites.rebuild_image", "sites.rebuild_image"], await QueuedKindsAsync(superuser, "sites.rebuild_image"));
        await RebuildingAsync(client, "shop.example.test");

        // A rebuild whose job is gone is queued again after a day, for a pinned deployment too.
        await ExecuteAsync(superuser, "DELETE FROM core.jobs WHERE kind = 'sites.rebuild_image'", Cancel);
        await ExecuteAsync(superuser, "UPDATE sites.deployments SET rebuild_queued_at = now() - interval '25 hours' WHERE rebuild_queued_at IS NOT NULL", Cancel);
        await host.EnqueueJobAsync(Orvano.Modules.Sites.SitesJobs.Sweep, Orvano.Infrastructure.Pipeline.NoPayload.Value, Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(["sites.rebuild_image", "sites.rebuild_image"], await QueuedKindsAsync(superuser, "sites.rebuild_image"));

        // A project builds one image at a time, and the other waits 20 seconds: with one job left, which one runs is no race.
        await ExecuteAsync(superuser, $"DELETE FROM core.jobs WHERE kind = 'sites.rebuild_image' AND payload::text LIKE '%{unproven}%'", Cancel);
        Assert.Equal(["sites.rebuild_image"], await QueuedKindsAsync(superuser, "sites.rebuild_image"));
        await RebuiltAsync(host, client, superuser, executor, pinned, "shop.example.test");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pinning_a_domain_to_a_deployment_whose_image_is_gone_queues_its_rebuild(bool create)
    {
        var (host, superuser, admin, executor, dns) = await StartWithDomainsAndExecutorAsync();
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Pin", Cancel);
        var (gone, there, _) = await ThreeDeploymentsAsync(host, client, admin, project);
        const string Name = "shop.example.test";
        if (!create)
        {
            dns.PublishFor(await client.AddDomainAsync(admin, project, Name));
        }

        executor.MissingImages[gone] = true;
        async Task SetAsync(string deployment, bool dryRun = false)
        {
            var target = new { site = "shop", deployment_id = deployment };
            var request = create
                ? Domains(HttpMethod.Post, "", admin, project, new { domain = dryRun ? "dry.example.test" : Name, target })
                : Domains(HttpMethod.Patch, "/" + Name, admin, project, new { target });
            await ChangeAsync(client, request, dryRun, create ? HttpStatusCode.Created : HttpStatusCode.OK);
        }

        await SetAsync(gone, dryRun: true);
        if (!create)
        {
            await SetAsync(there);
        }

        Assert.Empty(await QueuedKindsAsync(superuser, "sites.rebuild_image"));
        await SetAsync(gone);

        Assert.Equal(["sites.rebuild_image"], await QueuedKindsAsync(superuser, "sites.rebuild_image"));
        if (create)
        {
            dns.PublishFor(await JsonAsync(await client.SendAsync(Domains(HttpMethod.Get, "/" + Name, admin, project), Cancel), HttpStatusCode.OK, Cancel));
        }

        await client.VerifyDomainAsync(admin, project, Name);
        await RebuildingAsync(client, Name);
        await RebuiltAsync(host, client, superuser, executor, gone, Name);
    }

    [Fact]
    public async Task Setting_the_target_a_domain_has_again_queues_its_rebuild_only_when_its_image_is_gone()
    {
        var (host, superuser, admin, executor, dns) = await StartWithDomainsAndExecutorAsync();
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Again", Cancel);
        var (pinned, _, _) = await ThreeDeploymentsAsync(host, client, admin, project);
        const string Name = "shop.example.test";
        dns.PublishFor(await client.AddDomainAsync(admin, project, Name));
        await client.VerifyDomainAsync(admin, project, Name);
        async Task<string> SetAsync(bool dryRun = false)
        {
            var request = Domains(HttpMethod.Patch, "/" + Name, admin, project, new { target = new { site = "shop", deployment_id = pinned } });
            return (await ChangeAsync(client, request, dryRun)).ToString();
        }

        // An executor that cannot be asked never stops the change, which queues nothing.
        executor.MissingImages[pinned] = true;
        executor.ImageCheckFailure = new ExecutorUnavailableException("away");
        var set = await SetAsync();
        var before = await EventTypesAsync(superuser);
        Assert.Equal(set, await SetAsync());
        executor.ImageCheckFailure = null;
        Assert.Equal(set, await SetAsync(dryRun: true));
        executor.MissingImages.Clear();
        Assert.Equal(set, await SetAsync());
        Assert.Empty(await QueuedKindsAsync(superuser, "sites.rebuild_image"));

        executor.MissingImages[pinned] = true;
        Assert.Equal(set, await SetAsync());
        Assert.Equal(set, await SetAsync());

        Assert.Equal(["sites.rebuild_image"], await QueuedKindsAsync(superuser, "sites.rebuild_image"));
        Assert.Equal(before, await EventTypesAsync(superuser));
        await RebuildingAsync(client, Name);
        await RebuiltAsync(host, client, superuser, executor, pinned, Name);
        Assert.Equal([.. before, SiteDeploymentRebuilt.Type], await EventTypesAsync(superuser));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_image_rebuilt_for_a_project_that_went_meanwhile_is_removed(bool site)
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Gone", Cancel);
        string id;
        if (site)
        {
            await client.CreateNextSiteAsync(admin, project);
            id = (await client.DeployAsync(admin, project, NextSource(), "shop", "?promote=true")).GetProperty("id").GetString()!;
            await host.RunBuildsAsync();
        }
        else
        {
            await client.DeployedAsync(host, admin, project, ["any"]);
            id = await BuildIdAsync(client, admin, project);
        }

        await StartConsumersAsync(host);
        executor.MissingImages[id] = true;
        await RestoredAsync(host);
        executor.Behavior = async _ =>
        {
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
            return FakeExecutor.Succeeded("sha256:rebuilt");
        };
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(2, executor.Builds.Count);
        var removal = site ? "sites.delete_images" : "functions.delete_images";
        Assert.Single(await ColumnAsync(superuser, "SELECT kind FROM core.jobs WHERE kind = $1", Cancel, removal));
    }

    [Fact]
    public async Task Functions_forget_project_waits_for_a_backup_then_deletes()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Gone", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        var folder = Path.Combine(host.FunctionsRoot, "projects", ProjectId.Parse(project, null).Value.ToString("N"));
        Assert.True(Directory.Exists(folder));

        await host.Consumers().RunConsumerOnceAsync("functions_projects", Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("functions_projects", Cancel);

        await using (var backup = await host.Services.GetRequiredService<BackupFence>().TryEnterExclusiveAsync(Cancel))
        {
            Assert.NotNull(backup);
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        Assert.True(Directory.Exists(folder));
        Assert.Empty(executor.ForgottenProjects);
        Assert.Equal(1L, await ScalarAsync<long>(superuser,
            "SELECT count(*) FROM core.jobs WHERE kind = 'functions.forget_project' AND state = 'queued' AND run_at > now() + interval '4 minutes'", Cancel));

        await ExecuteAsync(superuser, "UPDATE core.jobs SET run_at = now() - interval '1 second' WHERE kind = 'functions.forget_project'", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.False(Directory.Exists(folder));
        Assert.Equal([project], executor.ForgottenProjects);
    }

    [Fact]
    public async Task Sites_forget_project_waits_for_a_backup_then_deletes()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Gone", Cancel);
        await client.CreateSiteAsync(admin, project);
        await client.DeployAsync(admin, project, SpaArchive());
        var folder = Path.Combine(host.SitesRoot, "projects", ProjectId.Parse(project, null).Value.ToString("N"));
        Assert.True(Directory.Exists(folder));

        await host.Consumers().RunConsumerOnceAsync("sites_projects", Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("sites_projects", Cancel);

        await using (var backup = await host.Services.GetRequiredService<BackupFence>().TryEnterExclusiveAsync(Cancel))
        {
            Assert.NotNull(backup);
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        Assert.True(Directory.Exists(folder));
        Assert.Equal(1L, await ScalarAsync<long>(superuser,
            "SELECT count(*) FROM core.jobs WHERE kind = 'sites.forget_project' AND state = 'queued' AND run_at > now() + interval '4 minutes'", Cancel));

        await ExecuteAsync(superuser, "UPDATE core.jobs SET run_at = now() - interval '1 second' WHERE kind = 'sites.forget_project'", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.False(Directory.Exists(folder));
        Assert.Equal(0L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM sites.sites", Cancel));
    }
}
