using System.Net;
using System.Text;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.GitHubTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0066: the webhook's checks and how a push is routed to links.</summary>
public sealed class GitHubWebhookTests(PostgresFixture postgres, GitHubStubFixture github) : IClassFixture<PostgresFixture>, IClassFixture<GitHubStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private sealed record Setup(OrvanoAppFactory Host, string Owner, TestSession Admin, HttpClient Client, GitHubStub Stub, StubRepository Repository, string Commit)
        : IAsyncDisposable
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
        var (host, owner, admin) = await StartWithGitHubAsync(postgres, stub, more: more);
        var client = host.Client();
        await CreateAppAsync(client, admin, stub);
        var commit = GitHubStub.NewCommit();
        var repository = stub.AddRepository("acme/api", 9301, 88, "main", commit, GitHubStub.Archive("acme/api", commit, ("fn/a/index.js", "a"), ("fn/b/index.js", "b")));
        return new Setup(host, owner, admin, client, stub, repository, commit);
    }

    private static async Task<string> LinkedProjectAsync(Setup s, string name, string function = "hello", string folder = "fn/a", string branch = "main")
    {
        var project = await s.Client.CreateProjectIdAsync(s.Admin, name, Cancel);
        await s.Client.CreateFunctionAsync(s.Admin, project, function);
        await LinkAsync(s, project, function, folder, branch);
        return project;
    }

    private static async Task LinkAsync(Setup s, string project, string function, string folder, string branch = "main")
    {
        using var linked = await s.Client.SendAsync(Fn(HttpMethod.Post, $"/{function}/github", s.Admin, project, new { repository = "acme/api", branch, folder }), Cancel);
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
    }

    private static async Task<JsonElement> DeliverAsync(Setup s, string body, HttpStatusCode status, string @event = "push", Guid? delivery = null) =>
        await JsonAsync(await s.Client.SendAsync(s.Stub.Delivery(@event, body, delivery), Cancel), status, Cancel);

    private static Task<long> DeployJobsAsync(Setup s) => ScalarAsync<long>(s.Owner, "SELECT count(*) FROM core.jobs WHERE kind = 'functions.deploy_push'", Cancel);

    // covers: AC-6
    [Fact]
    public async Task A_delivery_is_refused_for_each_bad_header_signature_or_target()
    {
        await using var s = await StartAsync();
        var body = GitHubStub.PushBody(s.Repository, "main", s.Commit, ["fn/a/index.js"]);

        var wrong = s.Stub.Delivery("push", body, signature: "sha256=" + new string('0', 64));
        Assert.Equal("github.signature_invalid", (await JsonAsync(await s.Client.SendAsync(wrong, Cancel), HttpStatusCode.Unauthorized, Cancel)).GetProperty("code").GetString());

        var unsigned = s.Stub.Delivery("push", body);
        unsigned.Headers.Remove("X-Hub-Signature-256");
        Assert.Equal("github.delivery_invalid", (await JsonAsync(await s.Client.SendAsync(unsigned, Cancel), HttpStatusCode.BadRequest, Cancel)).GetProperty("code").GetString());

        var noId = s.Stub.Delivery("push", body);
        noId.Headers.Remove("X-GitHub-Delivery");
        Assert.Equal("github.delivery_invalid", (await JsonAsync(await s.Client.SendAsync(noId, Cancel), HttpStatusCode.BadRequest, Cancel)).GetProperty("code").GetString());

        var otherApp = s.Stub.Delivery("push", body);
        otherApp.Headers.Remove("X-GitHub-Hook-Installation-Target-ID");
        otherApp.Headers.TryAddWithoutValidation("X-GitHub-Hook-Installation-Target-ID", "1");
        Assert.Equal("github.signature_invalid", (await JsonAsync(await s.Client.SendAsync(otherApp, Cancel), HttpStatusCode.Unauthorized, Cancel)).GetProperty("code").GetString());

        // JSON whose text cannot be read, half of a surrogate pair, is no delivery.
        foreach (var broken in new[] { """{"ref":"\ud800","commits":[],"repository":{}}""", """{"\udc00":1}""" })
        {
            Assert.Equal("github.delivery_invalid", (await DeliverAsync(s, broken, HttpStatusCode.BadRequest)).GetProperty("code").GetString());
        }

        // A body changed after signing.
        var tampered = s.Stub.Delivery("push", body);
        tampered.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body.Replace("main", "prod", StringComparison.Ordinal)));
        Assert.Equal("github.signature_invalid", (await JsonAsync(await s.Client.SendAsync(tampered, Cancel), HttpStatusCode.Unauthorized, Cancel)).GetProperty("code").GetString());

        Assert.Equal(0L, await ScalarAsync<long>(s.Owner, "SELECT count(*) FROM github.deliveries", Cancel));
        Assert.Equal("ok", (await DeliverAsync(s, "{\"zen\":\"Design for failure.\"}", HttpStatusCode.OK, "ping")).GetProperty("status").GetString());
    }

    // covers: AC-6
    [Fact]
    public async Task A_body_over_the_cap_is_refused_and_the_rate_limit_counts_per_address()
    {
        await using var s = await StartAsync(new Dictionary<string, string> { ["GitHub:MaxWebhookKb"] = "64", ["GitHub:WebhookRateLimit"] = "10" });
        var big = "{\"pad\":\"" + new string('x', (64 * 1024) - 9) + "\"}";
        Assert.Equal(64 * 1024 + 1, Encoding.UTF8.GetByteCount(big));
        Assert.Equal("github.delivery_too_large", (await DeliverAsync(s, big, HttpStatusCode.RequestEntityTooLarge, "ping")).GetProperty("code").GetString());

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 12; i++)
        {
            using var answer = await s.Client.SendAsync(s.Stub.Delivery("ping", $"{{\"zen\":\"{i}\"}}"), Cancel);
            statuses.Add(answer.StatusCode);
        }

        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
    }

    // covers: AC-6, AC-7
    [Fact]
    public async Task A_duplicate_delivery_does_nothing_and_stale_tag_deleted_and_empty_pushes_are_ignored()
    {
        await using var s = await StartAsync();
        await LinkedProjectAsync(s, "Dup");
        var id = Guid.NewGuid();
        var body = GitHubStub.PushBody(s.Repository, "main", s.Commit, ["fn/a/index.js"]);
        Assert.Equal(1, (await DeliverAsync(s, body, HttpStatusCode.Accepted, delivery: id)).GetProperty("queued").GetInt32());
        Assert.Equal("duplicate", (await DeliverAsync(s, body, HttpStatusCode.OK, delivery: id)).GetProperty("status").GetString());
        Assert.Equal(1L, await DeployJobsAsync(s));

        var old = DateTimeOffset.UtcNow.AddDays(-4);
        Assert.Equal("ignored", (await DeliverAsync(s, GitHubStub.PushBody(s.Repository, "main", GitHubStub.NewCommit(), ["fn/a/x"], old), HttpStatusCode.Accepted))
            .GetProperty("status").GetString());
        var asText = GitHubStub.PushBody(s.Repository, "main", GitHubStub.NewCommit(), ["fn/a/x"], old)
            .Replace($"\"pushed_at\":{old.ToUnixTimeSeconds()}", $"\"pushed_at\":\"{old:yyyy-MM-ddTHH:mm:ssZ}\"", StringComparison.Ordinal);
        Assert.Contains("\"pushed_at\":\"", asText, StringComparison.Ordinal);
        Assert.Equal("ignored", (await DeliverAsync(s, asText, HttpStatusCode.Accepted)).GetProperty("status").GetString());

        var tag = GitHubStub.PushBody(s.Repository, "main", GitHubStub.NewCommit(), ["fn/a/x"]).Replace("refs/heads/main", "refs/tags/v1", StringComparison.Ordinal);
        Assert.Equal("ignored", (await DeliverAsync(s, tag, HttpStatusCode.Accepted)).GetProperty("status").GetString());
        var deleted = GitHubStub.PushBody(s.Repository, "main", new string('0', 40), ["fn/a/x"]);
        Assert.Equal("ignored", (await DeliverAsync(s, deleted, HttpStatusCode.Accepted)).GetProperty("status").GetString());
        Assert.Equal("ignored", (await DeliverAsync(s, "{\"action\":\"created\"}", HttpStatusCode.Accepted, "installation")).GetProperty("status").GetString());
        Assert.Equal(1L, await DeployJobsAsync(s));
    }

    // covers: spec 0101 AC-15
    [Fact]
    public async Task A_signed_body_is_acted_on_once_whatever_its_unsigned_headers_say()
    {
        await using var s = await StartAsync();
        await LinkedProjectAsync(s, "Replay");
        var push = GitHubStub.PushBody(s.Repository, "main", s.Commit, ["fn/a/index.js"]);

        // The signature covers the body alone: under another event's name it is refused, and nothing is kept.
        foreach (var other in new[] { "pull_request", "ping" })
        {
            Assert.Equal("github.delivery_invalid", (await DeliverAsync(s, push, HttpStatusCode.BadRequest, other)).GetProperty("code").GetString());
        }

        Assert.Equal(0L, await ScalarAsync<long>(s.Owner, "SELECT count(*) FROM github.deliveries", Cancel));
        Assert.Equal(1, (await DeliverAsync(s, push, HttpStatusCode.Accepted)).GetProperty("queued").GetInt32());

        // Sent again under a new delivery ID, and as an event that does nothing.
        Assert.Equal("duplicate", (await DeliverAsync(s, push, HttpStatusCode.OK, delivery: Guid.NewGuid())).GetProperty("status").GetString());
        Assert.Equal("duplicate", (await DeliverAsync(s, push, HttpStatusCode.OK, "installation", Guid.NewGuid())).GetProperty("status").GetString());
        Assert.Equal(1L, await DeployJobsAsync(s));
        Assert.Equal(1L, await ScalarAsync<long>(s.Owner, "SELECT count(*) FROM github.deliveries", Cancel));
    }

    // covers: AC-7, AC-18
    [Fact]
    public async Task A_push_reaches_every_link_on_its_branch_and_skips_folders_it_does_not_touch()
    {
        await using var s = await StartAsync();
        var first = await LinkedProjectAsync(s, "One", folder: "fn/a");
        var second = await LinkedProjectAsync(s, "Two", folder: "fn/a");
        var untouched = await LinkedProjectAsync(s, "Three", folder: "fn/b");
        var root = await LinkedProjectAsync(s, "Four", folder: "");
        await LinkedProjectAsync(s, "Five", folder: "fn/a", branch: "dev");

        var touched = GitHubStub.PushBody(s.Repository, "main", s.Commit, ["fn/a/index.js"]);
        Assert.Equal(3, (await DeliverAsync(s, touched, HttpStatusCode.Accepted)).GetProperty("queued").GetInt32());
        foreach (var project in new[] { first, second, root })
        {
            Assert.Equal(["functions.deploy_push"], await FunctionJobsAsync(s.Owner, project));
        }

        Assert.Empty(await FunctionJobsAsync(s.Owner, untouched));
        await s.Host.FlushLogsAsync();
        var skipped = await s.Client.SearchLogsAsync(s.Admin, untouched, "service=functions");
        Assert.Contains(skipped, e => e.GetProperty("message").GetString()!.Contains(": skipped (no change under fn/b)", StringComparison.Ordinal));

        // A forced push has no trustworthy path list, so every link on the branch builds.
        var forced = GitHubStub.PushBody(s.Repository, "main", GitHubStub.NewCommit(), ["README.md"], forced: true);
        Assert.Equal(4, (await DeliverAsync(s, forced, HttpStatusCode.Accepted)).GetProperty("queued").GetInt32());

        // So does a push listing no commits.
        var unknown = GitHubStub.PushBody(s.Repository, "main", GitHubStub.NewCommit());
        Assert.Equal(4, (await DeliverAsync(s, unknown, HttpStatusCode.Accepted)).GetProperty("queued").GetInt32());
    }

    // covers: AC-7
    [Fact]
    public async Task The_fan_out_cap_skips_the_links_past_it()
    {
        await using var s = await StartAsync(new Dictionary<string, string> { ["Functions:GitHub:MaxLinksPerPush"] = "2" });
        await LinkedProjectAsync(s, "One");
        await LinkedProjectAsync(s, "Two");
        await LinkedProjectAsync(s, "Three");

        Assert.Equal(2, (await DeliverAsync(s, GitHubStub.PushBody(s.Repository, "main", s.Commit, ["fn/a/index.js"]), HttpStatusCode.Accepted))
            .GetProperty("queued").GetInt32());
        Assert.Equal(2L, await DeployJobsAsync(s));
    }

    // covers: AC-7
    [Fact]
    public async Task A_link_the_push_does_not_touch_takes_no_place_under_the_fan_out_cap()
    {
        await using var s = await StartAsync(new Dictionary<string, string> { ["Functions:GitHub:MaxLinksPerPush"] = "1" });
        await LinkedProjectAsync(s, "One", folder: "fn/b");
        var touched = await LinkedProjectAsync(s, "Two");
        var past = await LinkedProjectAsync(s, "Three");

        Assert.Equal(1, (await DeliverAsync(s, GitHubStub.PushBody(s.Repository, "main", s.Commit, ["fn/a/index.js"]), HttpStatusCode.Accepted))
            .GetProperty("queued").GetInt32());
        Assert.Equal(["functions.deploy_push"], await FunctionJobsAsync(s.Owner, touched));
        Assert.Empty(await FunctionJobsAsync(s.Owner, past));
    }

    // covers: AC-7
    [Fact]
    public async Task A_renamed_repository_still_reaches_its_links_by_id()
    {
        await using var s = await StartAsync();
        await LinkedProjectAsync(s, "Renamed");
        s.Repository.FullName = "acme/api-renamed";

        Assert.Equal(1, (await DeliverAsync(s, GitHubStub.PushBody(s.Repository, "main", s.Commit, ["fn/a/index.js"]), HttpStatusCode.Accepted))
            .GetProperty("queued").GetInt32());
    }
}
