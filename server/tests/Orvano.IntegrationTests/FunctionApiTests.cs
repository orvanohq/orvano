using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Orvano.Modules.Functions.Executor;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The thick part of spec 0055's API: functions list, update and delete, the caps, every executor answer before and after
/// acceptance, log text and caps, the long poll, cancel while building, retention, the project purge and access.
/// </summary>
public sealed class FunctionApiTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static string Lines(JsonElement log) =>
        string.Join("|", log.GetProperty("lines").EnumerateArray().Select(l => $"{l.GetProperty("stream").GetString()} {l.GetProperty("text").GetString()}"));

    private static Task SqlAsync(string owner, string sql, params object[] parameters) => ExecuteAsync(owner, sql, Cancel, parameters);

    private static Guid Uuid(string buildId) => BuildId.Parse(buildId, null).Value;

    /// <summary>Makes every queued function job due now.</summary>
    private static Task DueNowAsync(string owner) => SqlAsync(owner, "UPDATE core.jobs SET run_at = now() - interval '1 second' WHERE kind LIKE 'functions.%' AND state = 'queued'");

    // covers: AC-5, AC-14
    [Fact]
    public async Task Functions_are_listed_updated_and_deleted_with_their_builds()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);

        await client.CreateFunctionAsync(admin, project, "world", "dart3");
        await client.CreateFunctionAsync(admin, project);
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Post, "", admin, project, new { name = "hello", runtime = "node22" }), Cancel), HttpStatusCode.Conflict,
            "function.name_taken");
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Post, "", admin, project, new { name = "other", runtime = "cobol85" }), Cancel), HttpStatusCode.BadRequest,
            "request.validation_failed");
        foreach (var bad in new[] { "Hello", "-x", "x-", "a_b", new string('a', 64) })
        {
            await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Post, "", admin, project, new { name = bad, runtime = "node22" }), Cancel), HttpStatusCode.BadRequest,
                "request.validation_failed");
        }

        var list = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["hello", "world"], list.GetProperty("data").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Get, "/nobody", admin, project), Cancel), HttpStatusCode.NotFound, "function.not_found");

        // The same runtime changes nothing; another one is the next build's runtime.
        var same = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Patch, "/hello", admin, project, new { runtime = "node22" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("node22", same.GetProperty("runtime").GetString());
        var changed = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Patch, "/hello", admin, project, new { runtime = "dotnet10" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("dotnet10", changed.GetProperty("runtime").GetString());
        var queued = await client.UploadBuildAsync(admin, project, NodeSource());
        Assert.Equal("dotnet10", queued.GetProperty("runtime").GetString());
        Assert.EndsWith("/orvano-runtime-dotnet10:" + FunctionRuntimes.ReleaseVersion, queued.GetProperty("base_image").GetString(), StringComparison.Ordinal);

        var updated = Assert.Single(await FunctionPayloadsAsync(owner, project, "function.updated"));
        Assert.Equal("dotnet10", updated.GetProperty("runtime").GetString());

        // Deleting the function takes its active build, its source and queues the build's image removal.
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Fn(HttpMethod.Delete, "/hello", admin, project), Cancel)).StatusCode);
        var deleted = Assert.Single(await FunctionPayloadsAsync(owner, project, "function.deleted"));
        Assert.Equal(1, deleted.GetProperty("builds_deleted").GetInt32());
        Assert.Equal(1, deleted.GetProperty("builds_active").GetInt32());
        Assert.Empty(host.SourceFiles());
        Assert.Contains("functions.delete_images", await FunctionJobsAsync(owner, project));
        await host.RunBuildsAsync();
        Assert.Empty(executor.Builds);
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello", admin, project), Cancel), HttpStatusCode.NotFound, "function.not_found");
        Assert.Equal(["function.created", "function.created", "function.updated", "function_build.created", "function.deleted"], await FunctionOutboxAsync(owner, project));
    }

    // covers: AC-5, AC-6
    [Fact]
    public async Task The_function_cap_and_the_active_build_cap_refuse_before_any_write()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string>
        {
            ["Functions:MaxPerProject"] = "1",
            ["Functions:Builds:MaxActivePerProject"] = "1",
        });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);

        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Post, "", admin, project, new { name = "two", runtime = "node22" }), Cancel), HttpStatusCode.Conflict,
            "function.limit_reached");
        await client.UploadBuildAsync(admin, project, NodeSource());
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/builds", admin, project, content: SourceForm(NodeSource())), Cancel), HttpStatusCode.Conflict,
            "function_build.limit_reached");
        Assert.Single(host.SourceFiles());
        Assert.Equal(["function.created", "function_build.created"], await FunctionOutboxAsync(owner, project));

        // A build that ends frees its slot.
        await host.RunBuildsAsync();
        await client.UploadBuildAsync(admin, project, NodeSource());
    }

    // covers: AC-6
    [Fact]
    public async Task A_dry_run_upload_checks_the_archive_and_keeps_nothing()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);

        var request = Fn(HttpMethod.Post, "/hello/builds", admin, project, content: SourceForm(NodeSource()));
        request.Headers.Add("Orvano-Dry-Run", "true");
        var dry = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(dry.GetProperty("dry_run").GetBoolean());
        Assert.Equal(201, dry.GetProperty("status").GetInt32());

        var bad = Fn(HttpMethod.Post, "/hello/builds", admin, project, content: SourceForm(Zip(("../escape.js", "x"))));
        bad.Headers.Add("Orvano-Dry-Run", "true");
        await ProblemAsync(await client.SendAsync(bad, Cancel), (HttpStatusCode)422, "function_build.source_invalid");

        Assert.Empty(host.SourceFiles());
        Assert.Equal(["function.created"], await FunctionOutboxAsync(owner, project));
        Assert.Empty(await FunctionJobsAsync(owner, project));
    }

    // covers: AC-6
    [Fact]
    public async Task Two_parts_another_part_name_and_a_lying_content_type_are_refused()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);

        var two = SourceForm(NodeSource());
        two.Add(new ByteArrayContent(NodeSource()), "source", "again.zip");
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/builds", admin, project, content: two), Cancel), (HttpStatusCode)422,
            "function_build.source_invalid");
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/builds", admin, project, content: SourceForm(NodeSource(), part: "file")), Cancel),
            (HttpStatusCode)422, "function_build.source_invalid");

        var lying = SourceForm("#!/bin/sh\necho not a zip\n"u8.ToArray());
        lying.First().Headers.ContentType = new("application/zip");
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/builds", admin, project, content: lying), Cancel), (HttpStatusCode)422,
            "function_build.source_invalid");

        Assert.Empty(host.SourceFiles());
        Assert.Empty(Directory.Exists(Path.Combine(host.FunctionsRoot, "tmp")) ? Directory.GetFiles(Path.Combine(host.FunctionsRoot, "tmp")) : []);
        Assert.Equal(["function.created"], await FunctionOutboxAsync(owner, project));
    }

    // covers: AC-7
    [Fact]
    public async Task A_busy_executor_keeps_the_build_queued_until_it_is_free()
    {
        var executor = new FakeExecutor { Behavior = FakeExecutor.Refuses(SandboxErrors.Busy) };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var buildId = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
        var superuser = postgres.SuperuserFor(owner);

        await host.RunBuildsAsync();
        Assert.Equal("queued", (await client.BuildAsync(admin, project, buildId)).GetProperty("status").GetString());
        Assert.True(await ScalarAsync<bool>(superuser, "SELECT run_at > now() + interval '10 seconds' FROM core.jobs WHERE kind = 'functions.run_build'", Cancel));
        Assert.Single(host.SourceFiles());

        executor.Behavior = FakeExecutor.Succeeds();
        await DueNowAsync(superuser);
        await host.RunBuildsAsync();
        Assert.Equal("succeeded", (await client.BuildAsync(admin, project, buildId)).GetProperty("status").GetString());
        Assert.Equal(2, executor.Builds.Count);
    }

    // covers: AC-7, AC-8
    [Fact]
    public async Task A_build_waiting_past_the_queue_timeout_fails_by_why_it_waited()
    {
        var executor = new FakeExecutor { Behavior = FakeExecutor.Refuses(SandboxErrors.Busy) };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var superuser = postgres.SuperuserFor(owner);

        async Task<JsonElement> WaitedAsync()
        {
            var id = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
            await SqlAsync(superuser, "UPDATE functions.builds SET created_at = now() - interval '31 minutes' WHERE id = $1", Uuid(id));
            await host.RunBuildsAsync();
            return await client.BuildAsync(admin, project, id);
        }

        var busy = await WaitedAsync();
        Assert.Equal("failed", busy.GetProperty("status").GetString());
        Assert.Equal("queue_timeout", busy.GetProperty("failure").GetProperty("reason").GetString());
        Assert.Equal("system queue timeout", Lines(await client.LogsAsync(admin, project, busy.GetProperty("id").GetString()!)));

        executor.Behavior = _ => throw new ExecutorUnavailableException("connection refused");
        var away = await WaitedAsync();
        Assert.Equal("executor_unavailable", away.GetProperty("failure").GetProperty("reason").GetString());
        Assert.Equal("system executor unavailable", Lines(await client.LogsAsync(admin, project, away.GetProperty("id").GetString()!)));

        // The last attempt fails the build too, even inside the queue timeout.
        var last = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
        await SqlAsync(superuser, "UPDATE core.jobs SET attempts = 99 WHERE kind = 'functions.run_build' AND state = 'queued'");
        await host.RunBuildsAsync();
        Assert.Equal("executor_unavailable", (await client.BuildAsync(admin, project, last)).GetProperty("failure").GetProperty("reason").GetString());
        Assert.Empty(host.SourceFiles());
    }

    public static TheoryData<string, string, string?> Refusals => new()
    {
        { SandboxErrors.SourceInvalid.Code, FunctionBuildFailures.SourceInvalid, null },
        { SandboxErrors.SourceTooLarge.Code, FunctionBuildFailures.SourceTooLarge, "Functions:Builds:MaxSourceMb" },
        { SandboxErrors.BaseImageNotAllowed.Code, FunctionBuildFailures.RuntimeUnavailable, "Executor:Builds:BaseImages" },
        { SandboxErrors.LimitOutOfRange.Code, FunctionBuildFailures.Internal, "Functions:Builds:Timeout" },
        { SandboxErrors.InvalidRequest.Code, FunctionBuildFailures.Internal, null },
    };

    // covers: AC-7, AC-10
    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task An_executor_refusal_fails_the_build_with_its_reason(string code, string reason, string? setting)
    {
        var error = SandboxErrors.All.Single(e => e.Code == code);
        var executor = new FakeExecutor { Behavior = FakeExecutor.Refuses(error) };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var buildId = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;

        await host.RunBuildsAsync();

        var build = await client.BuildAsync(admin, project, buildId);
        Assert.Equal("failed", build.GetProperty("status").GetString());
        Assert.Equal(reason, build.GetProperty("failure").GetProperty("reason").GetString());
        var log = Lines(await client.LogsAsync(admin, project, buildId));
        Assert.StartsWith("system ", log, StringComparison.Ordinal);
        if (setting is not null)
        {
            Assert.Contains(setting, log, StringComparison.Ordinal);
        }

        Assert.Contains("functions.delete_images", await FunctionJobsAsync(owner, project));
        Assert.Empty(host.SourceFiles());
    }

    // covers: AC-7
    [Fact]
    public async Task A_build_found_building_is_interrupted_and_a_missing_source_fails_the_build()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var superuser = postgres.SuperuserFor(owner);

        var died = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
        await SqlAsync(superuser, "UPDATE functions.builds SET status = 'building', started_at = now() WHERE id = $1", Uuid(died));
        await host.RunBuildsAsync();
        var interrupted = await client.BuildAsync(admin, project, died);
        Assert.Equal("interrupted", interrupted.GetProperty("failure").GetProperty("reason").GetString());
        Assert.Equal("system build interrupted", Lines(await client.LogsAsync(admin, project, died)));

        var lost = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
        foreach (var file in host.SourceFiles())
        {
            File.Delete(Path.Combine(host.FunctionsRoot, file));
        }

        await host.RunBuildsAsync();
        Assert.Equal("source_missing", (await client.BuildAsync(admin, project, lost)).GetProperty("failure").GetProperty("reason").GetString());
        Assert.Empty(executor.Builds);
    }

    // covers: AC-7
    [Fact]
    public async Task A_second_build_of_a_project_waits_for_the_one_building()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        await client.CreateFunctionAsync(admin, project, "world");
        var superuser = postgres.SuperuserFor(owner);

        var first = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
        var second = (await client.UploadBuildAsync(admin, project, NodeSource(), "world")).GetProperty("id").GetString()!;
        // The first is building in another try; its own job is not due.
        await SqlAsync(superuser, "UPDATE functions.builds SET status = 'building', started_at = now() WHERE id = $1", Uuid(first));
        await SqlAsync(superuser, "UPDATE core.jobs SET run_at = now() + interval '1 day' WHERE kind = 'functions.run_build' AND payload->>'build_id' = $1", first);

        await host.RunBuildsAsync();
        Assert.Empty(executor.Builds);
        Assert.Equal("queued", (await client.BuildAsync(admin, project, second, "world")).GetProperty("status").GetString());

        await SqlAsync(superuser, "UPDATE functions.builds SET status = 'canceled', finished_at = now() WHERE id = $1", Uuid(first));
        await SqlAsync(superuser, "UPDATE core.jobs SET run_at = now() - interval '1 second' WHERE kind = 'functions.run_build' AND payload->>'build_id' = $1", second);
        await host.RunBuildsAsync();
        Assert.Equal("succeeded", (await client.BuildAsync(admin, project, second, "world")).GetProperty("status").GetString());
    }

    // covers: AC-8
    [Fact]
    public async Task Log_text_is_cleaned_cut_and_the_executors_truncation_is_stored_once()
    {
        var executor = new FakeExecutor
        {
            Behavior = async build =>
            {
                await build.StartAsync();
                await build.LogAsync("a\0b");
                await build.LogAsync("lone \uD800 surrogate");
                await build.LogAsync(new string('é', 10_000));
                await build.LogAsync("""{"type":"result","status":"succeeded","image_id":"sha256:fake"}""");
                await build.LogAsync("log truncated", "system");
                await build.LogAsync("after the cap");
                return FakeExecutor.Succeeded();
            },
        };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var buildId = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;

        await host.RunBuildsAsync();

        var log = await client.LogsAsync(admin, project, buildId);
        var lines = log.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("text").GetString()!).ToList();
        Assert.Equal(5, lines.Count);
        Assert.Equal("a�b", lines[0]);
        Assert.Equal("lone � surrogate", lines[1]);
        Assert.Equal(16_384, System.Text.Encoding.UTF8.GetByteCount(lines[2]));
        Assert.StartsWith("""{"type":"result""", lines[3], StringComparison.Ordinal);
        Assert.Equal("log truncated", lines[4]);
        Assert.True(log.GetProperty("truncated").GetBoolean());
        var build = await client.BuildAsync(admin, project, buildId);
        Assert.Equal("succeeded", build.GetProperty("status").GetString());
        Assert.Equal("sha256:built", (await ScalarAsync<string>(postgres.SuperuserFor(owner), "SELECT image_id FROM functions.builds", Cancel)));
        Assert.True(build.GetProperty("log_truncated").GetBoolean());
    }

    // covers: AC-8
    [Fact]
    public async Task A_log_past_the_byte_cap_ends_in_one_truncation_line()
    {
        var executor = new FakeExecutor
        {
            Behavior = async build =>
            {
                await build.StartAsync();
                for (var i = 0; i < 200; i++)
                {
                    await build.LogAsync($"{i:D4} " + new string('x', 995));
                }

                return FakeExecutor.Succeeded();
            },
        };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string> { ["Functions:Builds:MaxLogBytes"] = "65536" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var buildId = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;

        await host.RunBuildsAsync();

        var log = await client.LogsAsync(admin, project, buildId, "?limit=1000");
        var lines = log.GetProperty("lines").EnumerateArray().ToList();
        // Each line is 1,001 bytes with its newline: 65 fit under 65,536, then the one truncation line.
        Assert.Equal(66, lines.Count);
        Assert.StartsWith("0064 ", lines[^2].GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal("system", lines[^1].GetProperty("stream").GetString());
        Assert.Equal("log truncated", lines[^1].GetProperty("text").GetString());
        Assert.Single(lines, l => l.GetProperty("text").GetString() == "log truncated");
        Assert.True(log.GetProperty("truncated").GetBoolean());
        Assert.Equal("succeeded", (await client.BuildAsync(admin, project, buildId)).GetProperty("status").GetString());
    }

    // covers: AC-8
    [Fact]
    public async Task A_waiting_reader_gets_a_line_soon_after_the_executor_sends_it()
    {
        var release = new TaskCompletionSource();
        var executor = new FakeExecutor
        {
            Behavior = async build =>
            {
                await build.StartAsync();
                await build.LogAsync("first");
                await release.Task.WaitAsync(TimeSpan.FromSeconds(20), build.Token);
                return FakeExecutor.Succeeded();
            },
        };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var buildId = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;

        var reader = client.LogsAsync(admin, project, buildId, "?wait=20");
        await Task.Delay(300, Cancel);
        var watch = Stopwatch.StartNew();
        var job = host.RunBuildsAsync();
        var early = await reader.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"the line took {watch.Elapsed}");
        Assert.Equal("stdout first", Lines(early));
        Assert.False(early.GetProperty("done").GetBoolean());

        // The next wait ends with the build: no line, done.
        var rest = client.LogsAsync(admin, project, buildId, $"?wait=20&after={early.GetProperty("next_after").GetInt32()}");
        release.SetResult();
        await job;
        var end = await rest.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
        Assert.True(end.GetProperty("done").GetBoolean());
        Assert.Empty(end.GetProperty("lines").EnumerateArray());
    }

    // covers: AC-9, AC-7
    [Fact]
    public async Task Canceling_a_building_build_stops_the_executor_call_within_a_second()
    {
        var running = new TaskCompletionSource<FakeBuild>();
        var executor = new FakeExecutor
        {
            Behavior = async build =>
            {
                await build.StartAsync();
                await build.LogAsync("working");
                running.SetResult(build);
                await Task.Delay(Timeout.Infinite, build.Token);
                return FakeExecutor.Succeeded();
            },
        };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var buildId = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;

        var job = host.RunBuildsAsync();
        var build = await running.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancel);
        Assert.Equal("building", (await client.BuildAsync(admin, project, buildId)).GetProperty("status").GetString());

        var dry = Fn(HttpMethod.Post, $"/hello/builds/{buildId}/cancel", admin, project);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(build.Token.IsCancellationRequested);

        var watch = Stopwatch.StartNew();
        await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, $"/hello/builds/{buildId}/cancel", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        await WaitUntilAsync(() => build.Token.IsCancellationRequested, TimeSpan.FromSeconds(5));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1.5), $"the call stopped after {watch.Elapsed}");
        await job.WaitAsync(TimeSpan.FromSeconds(15), Cancel);

        var final = await client.BuildAsync(admin, project, buildId);
        Assert.Equal("canceled", final.GetProperty("status").GetString());
        var log = await client.LogsAsync(admin, project, buildId);
        Assert.EndsWith("system build canceled", Lines(log), StringComparison.Ordinal);
        Assert.True(log.GetProperty("done").GetBoolean());
        Assert.Contains("functions.delete_images", await FunctionJobsAsync(owner, project));
        Assert.Empty(host.SourceFiles());
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < timeout, "timed out");
            await Task.Delay(20, Cancel);
        }
    }

    // covers: AC-13
    [Fact]
    public async Task Succeeded_builds_past_the_keep_count_are_deleted_and_their_images_removed()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string> { ["Functions:Builds:KeepSucceeded"] = "1" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);

        var old = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
        await host.RunBuildsAsync();
        var fresh = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
        await host.RunBuildsAsync();

        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Get, $"/hello/builds/{old}", admin, project), Cancel), HttpStatusCode.NotFound, "function_build.not_found");
        Assert.Equal("succeeded", (await client.BuildAsync(admin, project, fresh)).GetProperty("status").GetString());
        await DueNowAsync(postgres.SuperuserFor(owner));
        await host.RunBuildsAsync();
        Assert.Equal([old], executor.DeletedImages);
    }

    // covers: AC-13
    [Fact]
    public async Task Image_removal_waits_for_an_absent_executor()
    {
        var executor = new FakeExecutor { Behavior = _ => Task.FromResult(FakeExecutor.Failed(FunctionBuildFailures.ExitCode, 2)) };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var buildId = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
        await host.RunBuildsAsync();
        var superuser = postgres.SuperuserFor(owner);

        executor.DeleteFailure = new ExecutorUnavailableException("away");
        await DueNowAsync(superuser);
        await host.RunBuildsAsync();
        Assert.Empty(executor.DeletedImages);
        Assert.Contains("functions.delete_images", await ColumnAsync(superuser, "SELECT kind FROM core.jobs WHERE state = 'queued'", Cancel));

        executor.DeleteFailure = null;
        await DueNowAsync(superuser);
        await host.RunBuildsAsync();
        Assert.Equal([buildId], executor.DeletedImages);
    }

    // covers: AC-13, AC-14
    [Fact]
    public async Task The_daily_trim_deletes_old_builds_fails_stale_ones_and_removes_orphan_sources()
    {
        var executor = new FakeExecutor { Behavior = _ => Task.FromResult(FakeExecutor.Failed(FunctionBuildFailures.ExitCode, 1)) };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var superuser = postgres.SuperuserFor(owner);

        var old = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
        await host.RunBuildsAsync();
        await SqlAsync(superuser, "UPDATE functions.builds SET finished_at = now() - interval '31 days' WHERE id = $1", Uuid(old));
        var stale = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
        await SqlAsync(superuser, "UPDATE functions.builds SET created_at = now() - interval '2 days' WHERE id = $1", Uuid(stale));
        await SqlAsync(superuser, "UPDATE core.jobs SET run_at = now() + interval '1 day' WHERE kind = 'functions.run_build' AND state = 'queued'");
        var orphan = Path.Combine(host.FunctionsRoot, "projects", Path.GetDirectoryName(host.SourceFiles()[0])!.Split('/')[^1], $"{Guid.NewGuid():N}.tar");
        await File.WriteAllBytesAsync(orphan, [1, 2, 3], Cancel);
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddDays(-2));

        await SqlAsync(superuser, "INSERT INTO core.jobs (id, kind, payload, state, run_at, attempts, created_at) VALUES (gen_random_uuid(), 'functions.builds.trim', '{}', 'queued', now() - interval '1 second', 0, now())");
        await host.RunBuildsAsync();

        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Get, $"/hello/builds/{old}", admin, project), Cancel), HttpStatusCode.NotFound, "function_build.not_found");
        var failed = await client.BuildAsync(admin, project, stale);
        Assert.Equal("interrupted", failed.GetProperty("failure").GetProperty("reason").GetString());
        Assert.False(File.Exists(orphan));
        Assert.Single(host.SourceFiles()); // the stale build's source goes once the build is final, by the next trim
        Assert.Equal(2, (await FunctionPayloadsAsync(owner, project, "function_build.failed")).Count);
    }

    // covers: AC-13
    [Fact]
    public async Task A_deleted_project_loses_its_functions_builds_sources_and_executor_objects()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var gone = await client.CreateProjectIdAsync(admin, "Gone", Cancel);
        var kept = await client.CreateProjectIdAsync(admin, "Kept", Cancel);
        foreach (var project in new[] { gone, kept })
        {
            await client.CreateFunctionAsync(admin, project);
            await client.UploadBuildAsync(admin, project, NodeSource());
        }

        await host.Consumers().RunConsumerOnceAsync("functions_projects", Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{gone}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("functions_projects", Cancel);
        await SqlAsync(postgres.SuperuserFor(owner), "UPDATE core.jobs SET run_at = now() + interval '1 day' WHERE kind = 'functions.run_build'");
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal([gone], executor.ForgottenProjects);
        var superuser = postgres.SuperuserFor(owner);
        Assert.Equal(1L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM functions.functions", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM functions.builds", Cancel));
        Assert.False(Directory.Exists(Path.Combine(host.FunctionsRoot, "projects", ProjectId.Parse(gone, null).Value.ToString("N"))));
        Assert.Single(host.SourceFiles());
    }

    // covers: AC-11, AC-18
    [Fact]
    public async Task No_log_line_source_path_or_source_byte_reaches_orvanos_own_log()
    {
        var line = "planted-log-line-" + Guid.NewGuid().ToString("N");
        var path = "planted-path-" + Guid.NewGuid().ToString("N");
        var content = "planted-content-" + Guid.NewGuid().ToString("N");
        var executor = new FakeExecutor
        {
            Behavior = async build =>
            {
                await build.StartAsync();
                await build.LogAsync(line);
                await build.LogAsync(line, "stderr");
                return FakeExecutor.Failed(FunctionBuildFailures.ExitCode, 1);
            },
        };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var buildId = (await client.UploadBuildAsync(admin, project, Zip(($"{path}/index.js", content), ($"{path}/package.json", "{}")))).GetProperty("id").GetString()!;
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/builds", admin, project, content: SourceForm(Zip(($"../{path}", content)))), Cancel),
            (HttpStatusCode)422, "function_build.source_invalid");

        await host.RunBuildsAsync();

        Assert.Contains(line, Lines(await client.LogsAsync(admin, project, buildId)), StringComparison.Ordinal);
        var logs = host.Logs.AllText;
        Assert.Contains(buildId, logs, StringComparison.Ordinal);
        Assert.Contains("exit_code", logs, StringComparison.Ordinal);
        foreach (var planted in new[] { line, path, content })
        {
            Assert.DoesNotContain(planted, logs, StringComparison.Ordinal);
        }
    }

    // covers: AC-15
    [Fact]
    public async Task Viewers_read_agents_build_but_never_delete_and_projects_stay_apart()
    {
        var executor = new FakeExecutor();
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Fns", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var buildId = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Fn(HttpMethod.Get, "/hello/builds", viewer, project), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Fn(HttpMethod.Get, $"/hello/builds/{buildId}/logs", viewer, project), Cancel)).StatusCode);
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Post, "", viewer, project, new { name = "mine", runtime = "node22" }), Cancel), HttpStatusCode.Forbidden,
            "auth.role_required");
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/builds", viewer, project, content: SourceForm(NodeSource())), Cancel), HttpStatusCode.Forbidden,
            "auth.role_required");
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Post, $"/hello/builds/{buildId}/cancel", viewer, project), Cancel), HttpStatusCode.Forbidden,
            "auth.role_required");
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Delete, "/hello", viewer, project), Cancel), HttpStatusCode.Forbidden, "auth.role_required");

        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello", admin, other), Cancel), HttpStatusCode.NotFound, "function.not_found");
        await ProblemAsync(await client.SendAsync(Fn(HttpMethod.Get, $"/hello/builds/{buildId}", admin, other), Cancel), HttpStatusCode.NotFound, "function.not_found");

        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["functions.read", "functions.write"]);
        await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/functions", token, json: new { name = "agent", runtime = "node22" }), Cancel),
            HttpStatusCode.Created, Cancel);
        var upload = AsAgent(HttpMethod.Post, "/v1/functions/agent/builds", token);
        upload.Content = SourceForm(NodeSource());
        await JsonAsync(await client.SendAsync(upload, Cancel), HttpStatusCode.Created, Cancel);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(AsAgent(HttpMethod.Delete, "/v1/functions/agent", token), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(AsAgent(HttpMethod.Delete, $"/v1/functions/hello/builds/{buildId}", token), Cancel)).StatusCode);
    }
}
