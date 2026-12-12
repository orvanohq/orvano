using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Modules.Functions.Invocations;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The tracer of spec 0060: limits, a secret, a deploy on success and one invocation through the invoker.</summary>
public sealed class FunctionDeploymentTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const System.Text.Json.JsonValueKind JsonValueKindNull = System.Text.Json.JsonValueKind.Null;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_build_deployed_on_success_is_invoked_with_its_limits_and_the_project_secrets()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Deploys", Cancel);

        var function = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "", admin, project,
            new { name = "hello", runtime = "node22", timeout_ms = 20_000, memory_mb = 512, concurrency = 2 }), Cancel), HttpStatusCode.Created, Cancel);
        Assert.Equal(20_000, function.GetProperty("timeout_ms").GetInt32());
        Assert.Equal(512, function.GetProperty("memory_mb").GetInt32());
        Assert.Equal(2, function.GetProperty("concurrency").GetInt32());
        Assert.Equal(JsonValueKindNull, function.GetProperty("active_deployment").ValueKind);

        var secret = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/secrets", admin, project,
            new { name = "STRIPE_KEY", value = "sk_test_planted_value" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("STRIPE_KEY", secret.GetProperty("name").GetString());
        Assert.False(secret.TryGetProperty("value", out _));

        var queued = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/builds?deploy=true", admin, project, content: SourceForm(NodeSource())), Cancel),
            HttpStatusCode.Created, Cancel);
        Assert.True(queued.GetProperty("deploy").GetBoolean());
        var buildId = queued.GetProperty("id").GetString()!;

        await host.RunBuildsAsync();

        var build = Assert.Single(executor.Builds);
        Assert.DoesNotContain("sk_test_planted_value", System.Text.Encoding.UTF8.GetString(build.Source), StringComparison.Ordinal);
        var done = await client.BuildAsync(admin, project, buildId);
        Assert.Equal("succeeded", done.GetProperty("status").GetString());
        var deploymentId = done.GetProperty("deployment_id").GetString()!;
        Assert.StartsWith("dpl_", deploymentId, StringComparison.Ordinal);

        var read = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(deploymentId, read.GetProperty("active_deployment").GetProperty("id").GetString());
        Assert.Equal(buildId, read.GetProperty("active_deployment").GetProperty("build_id").GetString());

        FunctionInvocation invocation;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            invocation = await scope.ServiceProvider.GetRequiredService<FunctionInvoker>().InvokeAsync(ProjectId.Parse(project, null), "hello",
                new SandboxHttpRequest("POST", "/", null, null, null), Cancel);
        }

        Assert.Null(invocation.Failure);
        Assert.Equal(SandboxOutcome.Ok, invocation.Result!.Outcome);
        var sent = Assert.Single(executor.Invocations);
        Assert.Equal(project, sent.ProjectId);
        Assert.Equal("sha256:built", sent.ImageId);
        Assert.Equal(deploymentId, sent.Key);
        Assert.Equal(new SandboxLimits(512, 1, 20_000, 2), sent.Limits);
        Assert.Equal("sk_test_planted_value", Assert.Single(sent.Env!, e => e.Key == "STRIPE_KEY").Value);
        Assert.DoesNotContain("sk_test_planted_value", sent.ToString(), StringComparison.Ordinal);

        Assert.Equal(["function.created", "secret.created", "function_build.created", "function_build.started", "function_build.succeeded",
            "function_deployment.created", "function_deployment.activated"], await FunctionOutboxAsync(owner, project));
        Assert.Equal(["function.created function", "secret.created secret", "function_build.created function_build", "function_build.started function_build",
            "function_build.succeeded function_build", "function_deployment.created function_deployment", "function_deployment.activated function_deployment"],
            await FunctionAuditAsync(owner, project));
    }
}
