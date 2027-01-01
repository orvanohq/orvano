using System.Net;
using System.Text;
using System.Text.Json;
using Orvano.Modules.Functions.Invocations;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0060: deployments, activation and rollback, deploy on success and the inline deploy.</summary>
public sealed class FunctionDeploymentApiTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task<string> DeployedBuildAsync(OrvanoAppFactory host, HttpClient client, TestSession admin, string project, bool deploy = true)
    {
        var queued = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, $"/hello/builds?deploy={(deploy ? "true" : "false")}", admin, project,
            content: SourceForm(NodeSource())), Cancel), HttpStatusCode.Created, Cancel);
        await host.RunBuildsAsync();
        return queued.GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> DeploymentsAsync(HttpClient client, TestSession admin, string project) =>
        (await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello/deployments", admin, project), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("data");

    private static async Task<string?> ProblemCodeAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel)).RootElement.GetProperty("code").GetString();
    }

    // covers: AC-2, AC-4, AC-5, AC-6
    [Fact]
    public async Task Deployments_are_kept_a_rollback_is_one_activation_and_only_an_inactive_one_is_deleted()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Rollback", Cancel);
        await client.CreateFunctionAsync(admin, project);

        var first = await DeployedBuildAsync(host, client, admin, project);
        var second = await DeployedBuildAsync(host, client, admin, project);
        var list = await DeploymentsAsync(client, admin, project);
        Assert.Equal([second, first], list.EnumerateArray().Select(d => d.GetProperty("build_id").GetString()));
        Assert.Equal([true, false], list.EnumerateArray().Select(d => d.GetProperty("active").GetBoolean()));
        var older = list[1].GetProperty("id").GetString()!;
        var newer = list[0].GetProperty("id").GetString()!;

        // The rollback: one activation, and the invoker's next request names the older image's deployment.
        var rolled = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, $"/hello/deployments/{older}/activate", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(rolled.GetProperty("active").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, rolled.GetProperty("activated_at").ValueKind);
        var invocation = await host.InvokeAsync(project, "hello");
        Assert.Null(invocation.Failure);
        Assert.Equal(older, Assert.Single(executor.Invocations).Key);

        // Activating the active one writes nothing.
        var before = await FunctionOutboxAsync(owner, project);
        await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, $"/hello/deployments/{older}/activate", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(before, await FunctionOutboxAsync(owner, project));

        // The active deployment, and a build with a deployment, cannot be deleted; an inactive deployment goes with its build.
        Assert.Equal("function_deployment.active", await ProblemCodeAsync(await client.SendAsync(Fn(HttpMethod.Delete, $"/hello/deployments/{older}", admin, project), Cancel),
            HttpStatusCode.Conflict));
        Assert.Equal("function_build.deployed", await ProblemCodeAsync(await client.SendAsync(Fn(HttpMethod.Delete, $"/hello/builds/{second}", admin, project), Cancel),
            HttpStatusCode.Conflict));
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Fn(HttpMethod.Delete, $"/hello/deployments/{newer}", admin, project), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Fn(HttpMethod.Get, $"/hello/builds/{second}", admin, project), Cancel)).StatusCode);
        Assert.Single((await DeploymentsAsync(client, admin, project)).EnumerateArray());
        Assert.Contains("functions.delete_images", await FunctionJobsAsync(owner, project));

        var events = await FunctionOutboxAsync(owner, project);
        Assert.Equal(1, events.Count(e => e == "function_deployment.deleted"));
        Assert.Equal(3, events.Count(e => e == "function_deployment.activated"));
        var activated = (await FunctionPayloadsAsync(owner, project, "function_deployment.activated"))[^1];
        Assert.Equal(newer, activated.GetProperty("previous_deployment_id").GetString());
    }

    // covers: AC-4
    [Fact]
    public async Task A_deployment_is_made_only_from_a_succeeded_build_once_and_within_the_cap()
    {
        var executor = new FakeExecutor();
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string> { ["Functions:Deployments:MaxPerFunction"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Create", Cancel);
        await client.CreateFunctionAsync(admin, project);

        var queued = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
        Assert.Equal("function_deployment.build_not_succeeded", await ProblemCodeAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/deployments", admin, project,
            new { build = queued }), Cancel), HttpStatusCode.Conflict));
        await host.RunBuildsAsync();

        var made = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/deployments", admin, project, new { build = queued, activate = false }), Cancel),
            HttpStatusCode.Created, Cancel);
        Assert.False(made.GetProperty("active").GetBoolean());
        Assert.Equal("function_deployment.exists", await ProblemCodeAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/deployments", admin, project,
            new { build = queued }), Cancel), HttpStatusCode.Conflict));
        Assert.Equal("function_build.not_found", await ProblemCodeAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/deployments", admin, project,
            new { build = "bld_01jf0000000000000000000000" }), Cancel), HttpStatusCode.NotFound));

        // At the cap, a build with deploy=true succeeds and says in its log why no deployment was made.
        var capped = await DeployedBuildAsync(host, client, admin, project);
        var build = await client.BuildAsync(admin, project, capped);
        Assert.Equal("succeeded", build.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, build.GetProperty("deployment_id").ValueKind);
        Assert.Contains("deployment not created", (await client.LogsAsync(admin, project, capped)).GetRawText(), StringComparison.Ordinal);
        Assert.Equal("function_deployment.limit_reached", await ProblemCodeAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/deployments", admin, project,
            new { build = capped }), Cancel), HttpStatusCode.Conflict));
    }

    // covers: AC-2
    [Fact]
    public async Task A_build_that_ends_after_a_newer_one_is_deployed_inactive()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Order", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var older = (await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/builds?deploy=true", admin, project, content: SourceForm(NodeSource())), Cancel),
            HttpStatusCode.Created, Cancel)).GetProperty("id").GetString()!;
        var newer = (await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/builds?deploy=true", admin, project, content: SourceForm(NodeSource())), Cancel),
            HttpStatusCode.Created, Cancel)).GetProperty("id").GetString()!;

        // The newer build runs first; the older one ends after it.
        await ExecuteAsync(postgres.SuperuserFor(owner), "UPDATE core.jobs SET run_at = now() + interval '1 day' WHERE kind = 'functions.run_build' AND payload->>'build_id' = $1",
            Cancel, older);
        await host.RunBuildsAsync();
        await ExecuteAsync(postgres.SuperuserFor(owner), "UPDATE core.jobs SET run_at = now() - interval '1 second' WHERE kind = 'functions.run_build'", Cancel);
        await host.RunBuildsAsync();

        var list = await DeploymentsAsync(client, admin, project);
        var byBuild = list.EnumerateArray().ToDictionary(d => d.GetProperty("build_id").GetString()!, d => d.GetProperty("active").GetBoolean());
        Assert.True(byBuild[newer]);
        Assert.False(byBuild[older]);
        Assert.Contains("deployment created, not activated", (await client.LogsAsync(admin, project, older)).GetRawText(), StringComparison.Ordinal);
    }

    // covers: AC-3
    [Fact]
    public async Task An_inline_deploy_stores_a_checked_tar_and_refuses_bad_files_without_quoting_them()
    {
        var executor = new FakeExecutor();
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string> { ["Functions:Builds:MaxInlineMb"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Inline", Cancel);
        await client.CreateFunctionAsync(admin, project);
        const string Planted = "planted-inline-content";

        var queued = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/deploy", admin, project, new
        {
            files = new object[]
            {
                new { path = "index.js", content = "export default () => new Response('" + Planted + "');" },
                new { path = "lib/run.sh", content = Convert.ToBase64String(Encoding.UTF8.GetBytes("#!/bin/sh\n")), encoding = "base64", executable = true },
                new { path = "lib/__init__.py", content = "" },
            },
        }), Cancel), HttpStatusCode.Created, Cancel);
        Assert.True(queued.GetProperty("deploy").GetBoolean());
        Assert.DoesNotContain(Planted, queued.GetRawText(), StringComparison.Ordinal);
        await host.RunBuildsAsync();

        var build = Assert.Single(executor.Builds);
        Assert.Equal(["d lib/", "f index.js", "f lib/__init__.py", "f lib/run.sh"], build.Entries().Order(StringComparer.Ordinal));
        Assert.Contains(Planted, build.FileText("index.js"), StringComparison.Ordinal);
        Assert.NotEqual(JsonValueKind.Null, (await client.BuildAsync(admin, project, queued.GetProperty("id").GetString()!)).GetProperty("deployment_id").ValueKind);

        foreach (var (files, code) in new (object[] Files, string Code)[]
        {
            ([new { path = "../escape.js", content = Planted }], "function_build.source_invalid"),
            ([new { path = "a.js", content = Planted }, new { path = "a.js", content = Planted }], "function_build.source_invalid"),
            ([new { path = "a.js", content = Planted, encoding = "base64" }], "function_build.source_invalid"),
            ([new { path = "a", content = "x" }, new { path = "a/b.js", content = "x" }], "function_build.source_invalid"),
        })
        {
            using var refused = await client.SendAsync(Fn(HttpMethod.Post, "/hello/deploy", admin, project, new { files }), Cancel);
            var body = await refused.Content.ReadAsStringAsync(Cancel);
            Assert.True(refused.StatusCode == HttpStatusCode.UnprocessableEntity, body);
            Assert.Equal(code, JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
            Assert.DoesNotContain(Planted, body, StringComparison.Ordinal);
        }

        var large = new string('a', 1024 * 1024 + 1);
        Assert.Equal("function_build.source_too_large", await ProblemCodeAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/deploy", admin, project,
            new { files = new[] { new { path = "big.js", content = large } } }), Cancel), HttpStatusCode.RequestEntityTooLarge));
        Assert.Single(executor.Builds);
    }

    // covers: AC-1, AC-10
    [Fact]
    public async Task Run_limits_are_checked_on_create_and_update_and_lowered_to_the_instance_maximum_at_call_time()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string>
        {
            ["Functions:Runs:MaxMemoryMb"] = "512",
            ["Functions:Runs:MaxConcurrency"] = "3",
            ["Functions:Runs:DefaultConcurrency"] = "3",
        });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Limits", Cancel);

        using (var refused = await client.SendAsync(Fn(HttpMethod.Post, "", admin, project, new { name = "hello", runtime = "node22", memory_mb = 1024 }), Cancel))
        {
            Assert.Equal("request.validation_failed", await ProblemCodeAsync(refused, HttpStatusCode.BadRequest));
        }

        var made = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "", admin, project, new { name = "hello", runtime = "node22" }), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Equal((15_000, 256, 3), (made.GetProperty("timeout_ms").GetInt32(), made.GetProperty("memory_mb").GetInt32(), made.GetProperty("concurrency").GetInt32()));
        Assert.Equal("request.validation_failed", await ProblemCodeAsync(await client.SendAsync(Fn(HttpMethod.Patch, "/hello", admin, project, new { concurrency = 4 }), Cancel),
            HttpStatusCode.BadRequest));
        var updated = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Patch, "/hello", admin, project, new { memory_mb = 512 }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(512, updated.GetProperty("memory_mb").GetInt32());
        var superuser = postgres.SuperuserFor(owner);
        var diff = await ScalarAsync<string>(superuser,
            "SELECT diff::text FROM core.audit_events WHERE action = 'function.updated' ORDER BY occurred_at DESC LIMIT 1", Cancel);
        Assert.Contains("memory_mb", diff, StringComparison.Ordinal);
        Assert.DoesNotContain("timeout_ms", diff, StringComparison.Ordinal);

        // Values stored under higher maxima (an operator lowered them since) stay stored and are sent lowered.
        await DeployedBuildAsync(host, client, admin, project);
        await ExecuteAsync(superuser, "UPDATE functions.functions SET memory_mb = 2048, concurrency = 10, timeout_ms = 20000", Cancel);
        Assert.Null((await host.InvokeAsync(project, "hello")).Failure);
        Assert.Equal(new Orvano.Wire.Sandbox.SandboxLimits(512, 1, 20_000, 3), Assert.Single(executor.Invocations).Limits);
        var stored = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(2048, stored.GetProperty("memory_mb").GetInt32());
    }

    // covers: AC-6
    [Fact]
    public async Task The_keep_count_trim_spares_and_never_counts_builds_with_a_deployment()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string> { ["Functions:Builds:KeepSucceeded"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Trim", Cancel);
        await client.CreateFunctionAsync(admin, project);

        var deployed = await DeployedBuildAsync(host, client, admin, project);
        var plainOld = await DeployedBuildAsync(host, client, admin, project, deploy: false);
        var plainNew = await DeployedBuildAsync(host, client, admin, project, deploy: false);
        var deployedNew = await DeployedBuildAsync(host, client, admin, project);

        // Keep one: of the builds with no deployment only the newest stays; the deployed ones neither go nor count.
        foreach (var kept in new[] { deployed, plainNew, deployedNew })
        {
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Fn(HttpMethod.Get, $"/hello/builds/{kept}", admin, project), Cancel)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Fn(HttpMethod.Get, $"/hello/builds/{plainOld}", admin, project), Cancel)).StatusCode);
        Assert.Equal(2, (await DeploymentsAsync(client, admin, project)).GetArrayLength());

        await ExecuteAsync(postgres.SuperuserFor(owner), "UPDATE core.jobs SET run_at = now() - interval '1 second' WHERE kind = 'functions.delete_images' AND state = 'queued'",
            Cancel);
        await host.RunBuildsAsync();
        Assert.Equal([plainOld], executor.DeletedImages);
    }
}

/// <summary>Calls <see cref="FunctionInvoker"/> in a scope of the host.</summary>
internal static class InvokerTestSupport
{
    public static async Task<FunctionInvocation> InvokeAsync(this OrvanoAppFactory host, string project, string function, string? bodyBase64 = null)
    {
        await using var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateAsyncScope(host.Services);
        var invoker = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<FunctionInvoker>(scope.ServiceProvider);
        return await invoker.InvokeAsync(ProjectId.Parse(project, null), function, new Orvano.Wire.Sandbox.SandboxHttpRequest("POST", "/", null, null, bodyBase64),
            TestContext.Current.CancellationToken);
    }
}
