using System.Net;
using System.Security.Cryptography;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.GitHubTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0066: the <c>functions.deploy_push</c> job, its order and races, its failures and retries.</summary>
public sealed class GitHubDeployJobTests(PostgresFixture postgres, GitHubStubFixture github) : IClassFixture<PostgresFixture>, IClassFixture<GitHubStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private sealed record Setup(OrvanoAppFactory Host, string Owner, TestSession Admin, HttpClient Client, GitHubStub Stub, FakeExecutor Executor,
        StubRepository Repository, string Project) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.DisposeAsync();
        }
    }

    private async Task<Setup> StartAsync(IReadOnlyDictionary<string, string>? more = null)
    {
        var stub = github.Stub;
        stub.Reset();
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithGitHubAsync(postgres, stub, executor, more);
        var client = host.Client();
        await CreateAppAsync(client, admin, stub);
        var commit = GitHubStub.NewCommit();
        var repository = stub.AddRepository("acme/api", 9401, 99, "main", commit, Archive(commit, "v0"));
        var project = await client.CreateProjectIdAsync(admin, "Jobs", Cancel);
        await client.CreateFunctionAsync(admin, project);
        using var linked = await client.SendAsync(Fn(HttpMethod.Post, "/hello/github", admin, project, new { repository = "acme/api", branch = "main", folder = "fn" }), Cancel);
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        return new Setup(host, owner, admin, client, stub, executor, repository, project);
    }

    private static byte[] Archive(string commit, string version) =>
        GitHubStub.Archive("acme/api", commit, ("fn/index.js", $"export default () => '{version}';"), ("fn/package.json", """{"name":"hello"}"""));

    /// <summary>Moves the branch to a new commit and delivers its push, pushed at <paramref name="pushedAt"/>.</summary>
    private static async Task<string> PushAsync(Setup s, string version, DateTimeOffset? pushedAt = null, string? commit = null)
    {
        commit ??= GitHubStub.NewCommit();
        s.Repository.Branches["main"] = commit;
        s.Repository.Archives[commit] = Archive(commit, version);
        await DeliverAsync(s, commit, pushedAt);
        return commit;
    }

    private static async Task DeliverAsync(Setup s, string commit, DateTimeOffset? pushedAt = null)
    {
        using var answer = await s.Client.SendAsync(s.Stub.Delivery("push", GitHubStub.PushBody(s.Repository, "main", commit, ["fn/index.js"], pushedAt)), Cancel);
        Assert.Equal(1, (await JsonAsync(answer, HttpStatusCode.Accepted, Cancel)).GetProperty("queued").GetInt32());
    }

    private static Task<List<string>> BuildsAsync(Setup s) =>
        ColumnAsync(s.Owner, "SELECT git_commit || ' ' || status || ' ' || coalesce(failure_reason, '-') FROM functions.builds ORDER BY created_at, id", Cancel);

    private static Task<List<string>> PushJobsAsync(Setup s) =>
        ColumnAsync(s.Owner, "SELECT state || ' ' || attempts FROM core.jobs WHERE kind = 'functions.deploy_push' ORDER BY created_at, id", Cancel);

    private static Task DueNowAsync(Setup s, int? attempts = null) =>
        ExecuteAsync(s.Owner, attempts is { } n
            ? $"UPDATE core.jobs SET run_at = now(), attempts = {n} WHERE kind = 'functions.deploy_push' AND state = 'queued'"
            : "UPDATE core.jobs SET run_at = now() WHERE kind = 'functions.deploy_push' AND state = 'queued'", Cancel);

    // covers: AC-9
    [Fact]
    public async Task An_older_push_whose_job_runs_after_a_newer_build_makes_no_build()
    {
        await using var s = await StartAsync();
        var older = await PushAsync(s, "old");
        await ExecuteAsync(s.Owner, "UPDATE core.jobs SET run_at = now() + interval '1 hour' WHERE kind = 'functions.deploy_push'", Cancel);
        var newer = await PushAsync(s, "new");
        await s.Host.RunBuildsAsync();
        await s.Host.RunBuildsAsync();
        Assert.Equal([$"{newer} succeeded -"], await BuildsAsync(s));

        // The older push's job runs last, with its commit the branch head again: the order check by receipt still refuses it.
        s.Repository.Branches["main"] = older;
        await DueNowAsync(s);
        await s.Host.RunBuildsAsync();
        Assert.Equal([$"{newer} succeeded -"], await BuildsAsync(s));
        Assert.Empty(await PushJobsAsync(s));
        Assert.Single(s.Executor.Builds);
    }

    // covers: AC-9
    [Fact]
    public async Task A_push_the_branch_moved_past_is_superseded_and_the_same_commit_twice_builds_once()
    {
        await using var s = await StartAsync();
        var first = await PushAsync(s, "one");
        var second = await PushAsync(s, "two");
        await s.Host.RunBuildsAsync();
        await s.Host.RunBuildsAsync();
        Assert.Equal([$"{second} succeeded -"], await BuildsAsync(s));
        Assert.DoesNotContain(first, string.Join(' ', await BuildsAsync(s)), StringComparison.Ordinal);

        // A push of its own, so its body differs from the first one's: an equal body is a duplicate (spec 0101, AC-15).
        await DeliverAsync(s, second, DateTimeOffset.UtcNow.AddSeconds(2));
        await s.Host.RunBuildsAsync();
        Assert.Equal([$"{second} succeeded -"], await BuildsAsync(s));
        Assert.Empty(await PushJobsAsync(s));
    }

    // covers: AC-9, AC-17
    [Fact]
    public async Task A_link_changed_or_a_function_deleted_under_a_job_leaves_nothing()
    {
        await using var s = await StartAsync();
        await PushAsync(s, "one");
        using (var moved = await s.Client.SendAsync(Fn(HttpMethod.Post, "/hello/github", s.Admin, s.Project, new { repository = "acme/api", branch = "dev", folder = "fn" }), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        }

        await s.Host.RunBuildsAsync();
        Assert.Empty(await BuildsAsync(s));
        Assert.Empty(await PushJobsAsync(s));

        using (var back = await s.Client.SendAsync(Fn(HttpMethod.Post, "/hello/github", s.Admin, s.Project, new { repository = "acme/api", branch = "main", folder = "fn" }), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        }

        await PushAsync(s, "two");
        Assert.Equal(HttpStatusCode.NoContent, (await s.Client.SendAsync(Fn(HttpMethod.Delete, "/hello", s.Admin, s.Project), Cancel)).StatusCode);
        await s.Host.RunBuildsAsync();
        Assert.Empty(await BuildsAsync(s));
        Assert.Empty(s.Executor.Builds);
        Assert.Equal(0L, await ScalarAsync<long>(s.Owner, "SELECT count(*) FROM functions.github_links", Cancel));
    }

    // covers: AC-9, AC-11, AC-18
    [Fact]
    public async Task A_removed_installation_and_an_archive_over_the_cap_make_failed_builds()
    {
        await using var s = await StartAsync(new Dictionary<string, string> { ["Functions:GitHub:MaxArchiveMb"] = "1" });
        s.Stub.Fault = GitHubStubFault.ArchiveGone;
        var gone = await PushAsync(s, "gone");
        await s.Host.RunBuildsAsync();
        Assert.Equal([$"{gone} failed source_unavailable"], await BuildsAsync(s));
        var build = await ScalarAsync<string>(s.Owner, "SELECT 'bld_' || id::text FROM functions.builds", Cancel);
        Assert.NotNull(build);

        s.Stub.Fault = GitHubStubFault.None;
        var big = GitHubStub.NewCommit();
        s.Repository.Branches["main"] = big;
        s.Repository.Archives[big] = GitHubStub.Archive("acme/api", big, ("fn/index.js", Convert.ToHexString(RandomNumberGenerator.GetBytes(700 * 1024))));
        await DeliverAsync(s, big);
        await s.Host.RunBuildsAsync();
        Assert.Equal([$"{gone} failed source_unavailable", $"{big} failed source_too_large"], await BuildsAsync(s));
        Assert.Empty(s.Executor.Builds);
        Assert.All(s.Stub.Tokens, t => Assert.True(t.Revoked));

        await s.Host.FlushLogsAsync();
        var entries = await s.Client.SearchLogsAsync(s.Admin, s.Project, "service=functions");
        Assert.Contains(entries, e => e.GetProperty("message").GetString()!.Contains(": failed (source_too_large)", StringComparison.Ordinal));
    }

    // covers: AC-9, AC-11
    [Theory]
    [InlineData(GitHubStubFault.ArchiveDown)]
    [InlineData(GitHubStubFault.RateLimited)]
    [InlineData(GitHubStubFault.ForeignRedirect)]
    public async Task A_github_outage_retries_then_fails_source_unavailable_on_the_last_try(GitHubStubFault fault)
    {
        await using var s = await StartAsync();
        s.Stub.Fault = fault;
        var commit = await PushAsync(s, "one");
        await s.Host.RunBuildsAsync();
        Assert.Empty(await BuildsAsync(s));
        Assert.Equal(["queued 1"], await PushJobsAsync(s));

        await DueNowAsync(s, attempts: 19);
        await s.Host.RunBuildsAsync();
        Assert.Equal([$"{commit} failed source_unavailable"], await BuildsAsync(s));
        Assert.Empty(await PushJobsAsync(s));
        Assert.DoesNotContain(s.Stub.Calls, c => c.StartsWith("GET codeload/", StringComparison.Ordinal) && c.EndsWith(" auth", StringComparison.Ordinal));
    }

    // covers: AC-9
    [Fact]
    public async Task A_full_build_cap_retries_then_fails_queue_timeout_on_the_last_try()
    {
        await using var s = await StartAsync(new Dictionary<string, string> { ["Functions:Builds:MaxActivePerProject"] = "1" });
        await s.Client.UploadBuildAsync(s.Admin, s.Project, NodeSource());
        await ExecuteAsync(s.Owner, "UPDATE core.jobs SET run_at = now() + interval '1 hour' WHERE kind = 'functions.run_build'", Cancel);

        var commit = await PushAsync(s, "one");
        await s.Host.RunBuildsAsync();
        Assert.Equal(["queued 1"], await PushJobsAsync(s));
        Assert.Single(await BuildsAsync(s));

        await DueNowAsync(s, attempts: 19);
        await s.Host.RunBuildsAsync();
        Assert.Contains($"{commit} failed queue_timeout", await BuildsAsync(s));
        Assert.Empty(await PushJobsAsync(s));
    }

    // covers: AC-11
    [Fact]
    public async Task Every_token_is_narrowed_to_the_repository_and_contents_read()
    {
        await using var s = await StartAsync();
        s.Stub.AddRepository("acme/other", 9402, 99, "main", GitHubStub.NewCommit(), [1]);
        await PushAsync(s, "one");
        await s.Host.RunBuildsAsync();

        Assert.NotEmpty(s.Stub.Tokens);
        Assert.All(s.Stub.Tokens, t =>
        {
            Assert.True(t.Revoked);
            Assert.True(t.RepositoryIds is not null || t.RepositoryNames is ["api"]);
            Assert.DoesNotContain("write", t.Permissions, StringComparison.Ordinal);
        });

        // The job's own tokens name the repository by ID and read its contents.
        var job = s.Stub.Tokens.Where(t => t.Permissions.Contains("\"contents\":\"read\"", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(job);
        Assert.All(job, t => Assert.Equal([9401L], t.RepositoryIds!));
    }
}
