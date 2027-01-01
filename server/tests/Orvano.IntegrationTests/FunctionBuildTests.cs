using System.Net;
using Orvano.Wire.Functions;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The tracer of spec 0055: a function, an upload, a build through the executor, its log, events and audit rows.</summary>
public sealed class FunctionBuildTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-8
    [Fact]
    public async Task Log_lines_a_database_error_interrupts_are_stored_at_the_next_batch_and_the_log_goes_on()
    {
        var superuser = "";
        List<string> live = [];
        async Task<List<string>> StoredAsync(int count)
        {
            List<string> lines = [];
            for (var i = 0; i < 100 && lines.Count < count; i++)
            {
                await Task.Delay(50, Cancel);
                lines = await ColumnAsync(superuser, "SELECT text FROM functions.build_logs ORDER BY seq", Cancel);
            }

            return lines;
        }

        var executor = new FakeExecutor
        {
            Behavior = async build =>
            {
                await build.StartAsync();
                await build.LogAsync("one");
                await StoredAsync(1);
                await ExecuteAsync(superuser, "ALTER TABLE functions.build_logs RENAME TO build_logs_away", Cancel);
                await build.LogAsync("two");
                await Task.Delay(700, Cancel);
                await ExecuteAsync(superuser, "ALTER TABLE functions.build_logs_away RENAME TO build_logs", Cancel);
                await build.LogAsync("three");
                live = await StoredAsync(3);
                return FakeExecutor.Succeeded();
            },
        };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var build = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;

        await host.RunBuildsAsync();

        Assert.Equal(["one", "two", "three"], live);
        Assert.Equal("succeeded", (await client.BuildAsync(admin, project, build)).GetProperty("status").GetString());
        Assert.Single(executor.Builds);
    }

    [Fact]
    public async Task A_developer_uploads_a_source_and_the_build_succeeds_with_its_log_events_and_audit_rows()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);

        var runtimes = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/function_runtimes", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["node22", "dart3", "dotnet10"], runtimes.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        var nodeImage = $"{FunctionRuntimes.DefaultRegistry}/orvano-runtime-node22:{FunctionRuntimes.ReleaseVersion}";
        Assert.Equal(nodeImage, runtimes.GetProperty("items")[0].GetProperty("image").GetString());

        var created = await client.CreateFunctionAsync(admin, project);
        Assert.StartsWith("fnc_", created.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKindNull, created.GetProperty("latest_build").ValueKind);

        var queued = await client.UploadBuildAsync(admin, project, NodeSource());
        var buildId = queued.GetProperty("id").GetString()!;
        Assert.StartsWith("bld_", buildId, StringComparison.Ordinal);
        Assert.Equal("queued", queued.GetProperty("status").GetString());
        Assert.Equal(nodeImage, queued.GetProperty("base_image").GetString());
        Assert.Single(host.SourceFiles());

        await host.RunBuildsAsync();

        var build = Assert.Single(executor.Builds);
        Assert.Equal(project, build.Spec.ProjectId);
        Assert.Equal(buildId, build.Spec.BuildId);
        Assert.Equal(nodeImage, build.Spec.BaseImage);
        Assert.Equal(2048, build.Spec.Limits!.MemoryMb);
        Assert.Equal(["f index.js", "f package.json"], build.Entries().Where(e => e.StartsWith("f ", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.Equal("""{"name":"hello"}""", build.FileText("package.json"));

        var done = await client.BuildAsync(admin, project, buildId);
        Assert.Equal("succeeded", done.GetProperty("status").GetString());
        Assert.Equal("sha256:base", done.GetProperty("base_image_id").GetString());
        Assert.Equal(2, done.GetProperty("log_lines").GetInt32());
        Assert.Single(host.SourceFiles()); // kept for a rebuild after a restore (spec 0092, AC-18)

        var log = await client.LogsAsync(admin, project, buildId);
        Assert.Equal(["stdout installing", "stderr a warning"],
            log.GetProperty("lines").EnumerateArray().Select(l => $"{l.GetProperty("stream").GetString()} {l.GetProperty("text").GetString()}"));
        Assert.True(log.GetProperty("done").GetBoolean());
        Assert.Equal(2, log.GetProperty("next_after").GetInt32());

        var function = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("succeeded", function.GetProperty("latest_build").GetProperty("status").GetString());

        Assert.Equal(["function.created", "function_build.created", "function_build.started", "function_build.succeeded"], await FunctionOutboxAsync(owner, project));
        Assert.Equal(["function.created function", "function_build.created function_build", "function_build.started function_build", "function_build.succeeded function_build"],
            await FunctionAuditAsync(owner, project));
    }

    [Fact]
    public async Task A_failing_build_records_its_reason_and_exit_code_and_queues_its_image_removal()
    {
        var executor = new FakeExecutor
        {
            Behavior = async build =>
            {
                await build.StartAsync();
                await build.LogAsync("npm ERR! missing script", "stderr");
                return FakeExecutor.Failed(FunctionBuildFailures.ExitCode, 1);
            },
        };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var buildId = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;

        await host.RunBuildsAsync();

        var done = await client.BuildAsync(admin, project, buildId);
        Assert.Equal("failed", done.GetProperty("status").GetString());
        Assert.Equal("exit_code", done.GetProperty("failure").GetProperty("reason").GetString());
        Assert.Equal(1, done.GetProperty("failure").GetProperty("exit_code").GetInt64());
        Assert.Contains("functions.delete_images", await FunctionJobsAsync(owner, project));
        var failed = Assert.Single(await FunctionPayloadsAsync(owner, project, "function_build.failed"));
        Assert.Equal("exit_code", failed.GetProperty("failure_reason").GetString());
    }

    [Fact]
    public async Task A_queued_build_can_be_canceled_and_a_finished_one_deleted()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var buildId = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;

        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Delete, $"/hello/builds/{buildId}", admin, project), Cancel), HttpStatusCode.Conflict, "function_build.active");
        var canceled = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, $"/hello/builds/{buildId}/cancel", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("canceled", canceled.GetProperty("status").GetString());
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Post, $"/hello/builds/{buildId}/cancel", admin, project), Cancel), HttpStatusCode.Conflict, "function_build.finished");
        Assert.Empty(host.SourceFiles());

        // The job finds the build canceled and sends nothing.
        await host.RunBuildsAsync();
        Assert.Empty(executor.Builds);
        var log = await client.LogsAsync(admin, project, buildId);
        Assert.Equal(["system build canceled"], log.GetProperty("lines").EnumerateArray().Select(l => $"{l.GetProperty("stream").GetString()} {l.GetProperty("text").GetString()}"));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Fn(HttpMethod.Delete, $"/hello/builds/{buildId}", admin, project), Cancel)).StatusCode);
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Get, $"/hello/builds/{buildId}", admin, project), Cancel), HttpStatusCode.NotFound, "function_build.not_found");
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Fn(HttpMethod.Delete, "/hello", admin, project), Cancel)).StatusCode);
        Assert.Equal(["function.created", "function_build.created", "function_build.canceled", "function_build.deleted", "function.deleted"],
            await FunctionOutboxAsync(owner, project));
    }

    private const System.Text.Json.JsonValueKind JsonValueKindNull = System.Text.Json.JsonValueKind.Null;
}
