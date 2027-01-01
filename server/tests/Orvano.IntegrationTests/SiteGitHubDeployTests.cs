using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Sites.GitHub;
using Orvano.Wire;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.GitHubTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0087: a linked site deploys on push, its previews get stable aliases, and pull requests get one comment.</summary>
public sealed class SiteGitHubDeployTests(PostgresFixture postgres, GitHubStubFixture github) : IClassFixture<PostgresFixture>, IClassFixture<GitHubStubFixture>
{
    private const string Repo = "acme/web";
    private const long RepoId = 9101;
    private const long Installation = 88;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private sealed record World(OrvanoAppFactory Host, HttpClient Client, string Owner, TestSession Admin, string Project, StubRepository Repository) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.DisposeAsync();
        }
    }

    private async Task<World> StartAsync(object? link = null, IReadOnlyDictionary<string, string>? settings = null, FakeExecutor? executor = null)
    {
        var stub = github.Stub;
        stub.Reset();
        var (host, owner, admin) = await StartWithGitHubAsync(postgres, stub, executor, more: settings);
        var client = host.Client();
        await CreateAppAsync(client, admin, stub);
        var project = await client.CreateProjectIdAsync(admin, "Web", Cancel);
        await client.CreateSiteAsync(admin, project);
        var commit = GitHubStub.NewCommit();
        var repository = stub.AddRepository(Repo, RepoId, Installation, "main", commit, Source(commit, "prod v1"));
        if (link is not null)
        {
            await JsonAsync(await client.SendAsync(Sites(HttpMethod.Post, "/blog/github", admin, project, link), Cancel), HttpStatusCode.OK, Cancel);
        }

        return new World(host, client, owner, admin, project, repository);
    }

    private static byte[] Source(string commit, string marker) => GitHubStub.Archive(Repo, commit,
        ("site/index.html", $"<p>{marker}</p>"),
        ("site/about/index.html", "<p>about</p>"),
        ("README.md", "# web"));

    /// <summary>Moves <paramref name="branch"/> to a new commit serving <paramref name="marker"/>, delivers the push and runs the jobs.</summary>
    private async Task<string> PushAsync(World world, string branch, string marker, string[]? paths = null, int queued = 1)
    {
        var commit = GitHubStub.NewCommit();
        world.Repository.Branches[branch] = commit;
        world.Repository.Archives[commit] = Source(commit, marker);
        var answer = await DeliverAsync(world, "push", GitHubStub.PushBody(world.Repository, branch, commit, paths ?? ["site/index.html"]));
        Assert.Equal(queued, answer.GetProperty("queued").GetInt32());
        await RunAsync(world);
        return commit;
    }

    private async Task<JsonElement> DeliverAsync(World world, string @event, string body)
    {
        using var response = await world.Client.SendAsync(github.Stub.Delivery(@event, body), Cancel);
        return await JsonAsync(response, HttpStatusCode.Accepted, Cancel);
    }

    /// <summary>Runs the due jobs twice: a deploy, then the comments it queued.</summary>
    private static async Task RunAsync(World world)
    {
        await world.Host.RunDueJobsAsync();
        await world.Host.RunDueJobsAsync();
    }

    private static async Task<JsonElement> GetAsync(World world, string path, HttpStatusCode status = HttpStatusCode.OK) =>
        await JsonAsync(await world.Client.SendAsync(Sites(HttpMethod.Get, path, world.Admin, world.Project), Cancel), status, Cancel);

    private static async Task<JsonElement[]> AliasesAsync(World world) =>
        [.. (await GetAsync(world, "/blog/aliases")).GetProperty("data").EnumerateArray()];

    private static async Task<JsonElement[]> DeploymentsAsync(World world) =>
        [.. (await GetAsync(world, "/blog/deployments")).GetProperty("data").EnumerateArray()];

    private static readonly object DefaultLink = new { repository = Repo, production_branch = "main", folder = "site" };

    /// <summary>Moves <paramref name="branch"/> to a new commit and delivers its push without running any job.</summary>
    private async Task<string> DeliverPushAsync(World world, string branch, string marker)
    {
        var commit = GitHubStub.NewCommit();
        world.Repository.Branches[branch] = commit;
        world.Repository.Archives[commit] = Source(commit, marker);
        await DeliverAsync(world, "push", GitHubStub.PushBody(world.Repository, branch, commit, ["site/index.html"]));
        return commit;
    }

    /// <summary>Holds back the queued jobs of <paramref name="kind"/> whose payload names <paramref name="value"/>, or lets them run again.</summary>
    private static Task HoldJobsAsync(World world, string kind, string value, bool hold = true) =>
        ExecuteAsync(world.Owner, $"UPDATE core.jobs SET run_at = now() {(hold ? "+ interval '1 hour'" : "")} WHERE kind = $1 AND payload::text LIKE '%' || $2 || '%'",
            Cancel, kind, value);

    // covers: AC-2, AC-3, AC-5, AC-6, AC-7, AC-8, AC-15
    [Fact]
    public async Task A_linked_site_deploys_production_on_push_and_a_branch_preview_behind_a_stable_alias()
    {
        await using var world = await StartAsync();

        var link = await JsonAsync(await world.Client.SendAsync(Sites(HttpMethod.Post, "/blog/github", world.Admin, world.Project,
            new { repository = "ACME/Web", production_branch = "main", folder = "site" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(RepoId, link.GetProperty("repository_id").GetInt64());
        Assert.Equal(Repo, link.GetProperty("repository").GetString());
        Assert.Equal("site", link.GetProperty("folder").GetString());
        Assert.Equal("all", link.GetProperty("previews").GetString());
        Assert.Equal(JsonValueKind.Null, link.GetProperty("last_deployment").ValueKind);

        var production = await PushAsync(world, "main", "prod v2");
        Assert.Equal((HttpStatusCode.OK, "<p>prod v2</p>"), await world.Client.SiteTextAsync("blog"));
        var deployment = Assert.Single(await DeploymentsAsync(world));
        Assert.Equal("github", deployment.GetProperty("source").GetString());
        Assert.Equal("ready", deployment.GetProperty("status").GetString());
        Assert.Equal(production, deployment.GetProperty("git").GetProperty("commit").GetString());
        Assert.Equal("production", deployment.GetProperty("git").GetProperty("target").GetString());

        var preview = await PushAsync(world, "Feature/Login", "preview v1");
        Assert.Equal((HttpStatusCode.OK, "<p>prod v2</p>"), await world.Client.SiteTextAsync("blog"));
        Assert.Equal((HttpStatusCode.OK, "<p>preview v1</p>"), await world.Client.SiteTextAsync("feature-login--blog"));
        var alias = Assert.Single(await AliasesAsync(world));
        Assert.Equal("feature-login", alias.GetProperty("label").GetString());
        Assert.Equal("branch", alias.GetProperty("kind").GetString());
        Assert.Equal("Feature/Login", alias.GetProperty("branch").GetString());
        Assert.Equal("http://feature-login--blog.sites.test.localhost", alias.GetProperty("url").GetString());

        // A newer push of the branch moves the same alias; the older preview keeps its own address.
        await PushAsync(world, "Feature/Login", "preview v2");
        Assert.Equal((HttpStatusCode.OK, "<p>preview v2</p>"), await world.Client.SiteTextAsync("feature-login--blog"));
        var first = (await DeploymentsAsync(world)).Single(d => d.GetProperty("git").GetProperty("commit").GetString() == preview);
        Assert.Equal((HttpStatusCode.OK, "<p>preview v1</p>"), await world.Client.SiteTextAsync(PreviewLabel(first.GetProperty("id").GetString()!)));

        var read = await GetAsync(world, "/blog/github");
        Assert.Equal("Feature/Login", read.GetProperty("last_deployment").GetProperty("git").GetProperty("branch").GetString());

        // Every installation token was revoked, and the events carry no token.
        Assert.All(github.Stub.Tokens, t => Assert.True(t.Revoked));
        var payloads = await ColumnAsync(world.Owner, "SELECT payload::text FROM core.outbox_events WHERE project_id = $1", Cancel,
            ProjectId.Parse(world.Project, null).Value);
        Assert.DoesNotContain(payloads, p => github.Stub.IssuedTokens.Any(t => p.Contains(t, StringComparison.Ordinal)));
        Assert.Contains("site_github_link.created site", await SiteAuditAsync(world.Owner, world.Project));
        Assert.Contains("site_alias.created site", await SiteAuditAsync(world.Owner, world.Project));
    }

    // covers: AC-5
    [Fact]
    public async Task A_push_that_does_not_touch_the_folder_or_a_branch_previews_leave_out_queues_nothing()
    {
        await using var world = await StartAsync(new { repository = Repo, production_branch = "main", folder = "site", previews = "pull_requests" });

        await PushAsync(world, "main", "readme only", ["README.md"], queued: 0);
        await PushAsync(world, "feature", "no previews", queued: 0);
        Assert.Empty(await DeploymentsAsync(world));
        Assert.Empty(await AliasesAsync(world));
    }

    // covers: AC-5, AC-9
    [Fact]
    public async Task A_site_an_event_skips_takes_no_place_under_the_fan_out_cap()
    {
        await using var world = await StartAsync(new { repository = Repo, production_branch = "main", folder = "site", previews = "none" },
            new Dictionary<string, string> { ["Sites:GitHub:MaxLinksPerPush"] = "1" });
        foreach (var name in new[] { "guide", "past" })
        {
            await world.Client.CreateSiteAsync(world.Admin, world.Project, name);
            await JsonAsync(await world.Client.SendAsync(Sites(HttpMethod.Post, $"/{name}/github", world.Admin, world.Project, DefaultLink), Cancel), HttpStatusCode.OK, Cancel);
        }

        var commit = GitHubStub.NewCommit();
        var push = await DeliverAsync(world, "push", GitHubStub.PushBody(world.Repository, "feature", commit, ["site/index.html"]));
        Assert.Equal(1, push.GetProperty("queued").GetInt32());
        var opened = await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "opened", 7, "feature", commit));
        Assert.Equal(1, opened.GetProperty("queued").GetInt32());
    }

    // covers: AC-9, AC-11, AC-12
    [Fact]
    public async Task A_pull_request_gets_its_alias_and_one_comment_that_follows_the_branch_until_it_closes()
    {
        await using var world = await StartAsync(DefaultLink);
        var head = await PushAsync(world, "feature", "pr v1");

        var opened = await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "opened", 7, "feature", head));
        Assert.Equal(1, opened.GetProperty("queued").GetInt32());
        await RunAsync(world);

        Assert.Equal((HttpStatusCode.OK, "<p>pr v1</p>"), await world.Client.SiteTextAsync("pr-7--blog"));
        var comment = Assert.Single(github.Stub.Comments.Values);
        Assert.Equal(7, comment.Number);
        Assert.StartsWith("<!-- orvano:preview:sit_", comment.Body, StringComparison.Ordinal);
        Assert.Contains("Ready", comment.Body, StringComparison.Ordinal);
        Assert.Contains("http://pr-7--blog.sites.test.localhost", comment.Body, StringComparison.Ordinal);

        // A push to the head branch moves the pull request's alias and edits the same comment.
        var next = await PushAsync(world, "feature", "pr v2");
        Assert.Equal((HttpStatusCode.OK, "<p>pr v2</p>"), await world.Client.SiteTextAsync("pr-7--blog"));
        comment = Assert.Single(github.Stub.Comments.Values);
        Assert.Contains(next[..7], comment.Body, StringComparison.Ordinal);

        // Closing ends the alias's address and says so in the comment.
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "closed", 7, "feature", next, merged: true));
        await RunAsync(world);
        Assert.Equal(HttpStatusCode.NotFound, (await world.Client.SiteTextAsync("pr-7--blog")).Status);
        comment = Assert.Single(github.Stub.Comments.Values);
        Assert.Contains("Closed", comment.Body, StringComparison.Ordinal);
        var alias = (await AliasesAsync(world)).Single(a => a.GetProperty("kind").GetString() == "pull_request");
        Assert.True(alias.GetProperty("closed").GetBoolean());

        // An event older than the one applied changes nothing.
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "reopened", 7, "feature", next, DateTimeOffset.UtcNow.AddMinutes(-5)));
        await RunAsync(world);
        Assert.True((await AliasesAsync(world)).Single(a => a.GetProperty("kind").GetString() == "pull_request").GetProperty("closed").GetBoolean());
    }

    // covers: AC-9
    [Fact]
    public async Task A_pull_request_from_a_fork_builds_nothing()
    {
        await using var world = await StartAsync(DefaultLink);
        var answer = await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "opened", 3, "evil", GitHubStub.NewCommit(), fork: true));
        Assert.Equal(0, answer.GetProperty("queued").GetInt32());
        await RunAsync(world);
        Assert.Empty(await DeploymentsAsync(world));
        Assert.Empty(await AliasesAsync(world));
        Assert.Empty(github.Stub.Comments);
    }

    // covers: AC-9, AC-11
    [Fact]
    public async Task An_opened_pull_request_with_no_preview_deploys_its_head_commit()
    {
        await using var world = await StartAsync(new { repository = Repo, production_branch = "main", folder = "site", previews = "pull_requests" });
        var head = GitHubStub.NewCommit();
        world.Repository.Branches["topic"] = head;
        world.Repository.Archives[head] = Source(head, "from pr");

        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "opened", 12, "topic", head));
        await RunAsync(world);
        await RunAsync(world);

        Assert.Equal((HttpStatusCode.OK, "<p>from pr</p>"), await world.Client.SiteTextAsync("pr-12--blog"));
        Assert.DoesNotContain(await AliasesAsync(world), a => a.GetProperty("kind").GetString() == "branch");
        Assert.Contains("Ready", Assert.Single(github.Stub.Comments.Values).Body, StringComparison.Ordinal);
    }

    // covers: AC-10
    [Fact]
    public async Task Deleting_a_branch_deletes_its_alias()
    {
        await using var world = await StartAsync(DefaultLink);
        await PushAsync(world, "feature", "doomed");
        Assert.Single(await AliasesAsync(world));

        var answer = await DeliverAsync(world, "push", GitHubStub.DeletionBody(world.Repository, "feature"));
        Assert.Equal(1, answer.GetProperty("queued").GetInt32());
        await RunAsync(world);

        Assert.Empty(await AliasesAsync(world));
        Assert.Equal(HttpStatusCode.NotFound, (await world.Client.SiteTextAsync("feature--blog")).Status);
        Assert.Contains("site_alias.deleted", await SiteOutboxAsync(world.Owner, world.Project));
    }

    // covers: AC-6
    [Fact]
    public async Task A_commit_GitHub_will_not_serve_records_a_failed_deployment_with_its_reason()
    {
        await using var world = await StartAsync(DefaultLink);
        github.Stub.Fault = GitHubStubFault.ArchiveGone;
        await PushAsync(world, "main", "never");

        var failed = Assert.Single(await DeploymentsAsync(world));
        Assert.Equal("failed", failed.GetProperty("status").GetString());
        Assert.Equal("source_unavailable", failed.GetProperty("failure").GetProperty("reason").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await world.Client.SiteTextAsync("blog")).Status);
        Assert.Equal(["site_deployment.created", "site_deployment.build_failed"],
            (await SiteOutboxAsync(world.Owner, world.Project)).Where(t => t.StartsWith("site_deployment.", StringComparison.Ordinal)));
    }

    // covers: AC-14
    [Fact]
    public async Task Deploy_now_queues_the_branch_head_and_a_dry_run_queues_nothing()
    {
        await using var world = await StartAsync(DefaultLink);
        var head = world.Repository.Branches["main"];

        var dry = Sites(HttpMethod.Post, "/blog/github/deploy", world.Admin, world.Project, new { });
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var planned = (await JsonAsync(await world.Client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel)).GetProperty("result");
        Assert.Equal((head, "production"), (planned.GetProperty("commit").GetString(), planned.GetProperty("target").GetString()));
        await RunAsync(world);
        Assert.Empty(await DeploymentsAsync(world));

        await JsonAsync(await world.Client.SendAsync(Sites(HttpMethod.Post, "/blog/github/deploy", world.Admin, world.Project, new { }), Cancel),
            HttpStatusCode.OK, Cancel);
        await RunAsync(world);
        Assert.Equal((HttpStatusCode.OK, "<p>prod v1</p>"), await world.Client.SiteTextAsync("blog"));

        var missing = await world.Client.SendAsync(Sites(HttpMethod.Post, "/blog/github/deploy", world.Admin, world.Project, new { branch = "nope" }), Cancel);
        Assert.Equal("github.branch_not_found", (await JsonAsync(missing, HttpStatusCode.UnprocessableEntity, Cancel)).GetProperty("code").GetString());
    }

    // covers: AC-2, AC-3
    [Fact]
    public async Task Changing_or_removing_the_link_takes_the_aliases_it_ends()
    {
        await using var world = await StartAsync(DefaultLink);
        await PushAsync(world, "feature", "branch");
        Assert.Single(await AliasesAsync(world));

        await JsonAsync(await world.Client.SendAsync(Sites(HttpMethod.Post, "/blog/github", world.Admin, world.Project,
            new { repository = Repo, production_branch = "main", folder = "site", previews = "pull_requests" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Empty(await AliasesAsync(world));

        using (var deleted = await world.Client.SendAsync(Sites(HttpMethod.Delete, "/blog/github", world.Admin, world.Project), Cancel))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }

        var gone = await GetAsync(world, "/blog/github", HttpStatusCode.NotFound);
        Assert.Equal("site_github_link.not_found", gone.GetProperty("code").GetString());
        await PushAsync(world, "main", "unlinked", queued: 0);
    }

    // covers: AC-12
    [Fact]
    public async Task A_refused_comment_leaves_the_preview_working()
    {
        await using var world = await StartAsync(DefaultLink);
        github.Stub.Fault = GitHubStubFault.CommentsForbidden;
        var head = await PushAsync(world, "feature", "quiet");
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "opened", 9, "feature", head));
        await RunAsync(world);

        Assert.Equal((HttpStatusCode.OK, "<p>quiet</p>"), await world.Client.SiteTextAsync("pr-9--blog"));
        Assert.Empty(github.Stub.Comments);
        Assert.Equal(0L, await ScalarAsync<long>(world.Owner, "SELECT count(*) FROM core.jobs WHERE kind = 'sites.pr_comment'", Cancel));
    }

    // covers: AC-13
    [Fact]
    public async Task The_prune_removes_closed_aliases_and_old_previews_no_one_names()
    {
        await using var world = await StartAsync(DefaultLink);
        await PushAsync(world, "feature", "old preview");
        await PushAsync(world, "pinned", "pinned preview");
        var pinned = Assert.Single(await DeploymentsAsync(world), d => d.GetProperty("git").GetProperty("branch").GetString() == "pinned").GetProperty("id").GetString();
        await world.Client.AddDomainAsync(world.Admin, world.Project, "shop.example.test", new { site = "blog", deployment_id = pinned });
        var head = await PushAsync(world, "other", "kept preview");
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "opened", 4, "other", head));
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "closed", 4, "other", head, DateTimeOffset.UtcNow.AddSeconds(1)));
        await RunAsync(world);

        var site = await ScalarAsync<Guid>(world.Owner, "SELECT id FROM sites.sites WHERE project_id = $1", Cancel, ProjectId.Parse(world.Project, null).Value);
        await ExecuteAsync(world.Owner, "UPDATE sites.aliases SET closed_at = now() - interval '30 days', deployment_id = NULL, updated_at = now() - interval '30 days' WHERE site_id = $1 AND kind = 'pull_request'",
            Cancel, site);
        await ExecuteAsync(world.Owner, "UPDATE sites.aliases SET updated_at = now() - interval '60 days' WHERE site_id = $1 AND label IN ('feature', 'pinned')", Cancel, site);
        await ExecuteAsync(world.Owner, "UPDATE sites.deployments SET created_at = now() - interval '60 days' WHERE site_id = $1", Cancel, site);

        using (var scope = world.Host.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
            var job = ActivatorUtilities.CreateInstance<PrunePreviewsJob>(scope.ServiceProvider);
            await job.HandleAsync(new JobContext<NoPayload>(JobId.New(), new NoPayload(), 1, null, null, DateTimeOffset.UtcNow), Cancel);
        }

        var aliases = await AliasesAsync(world);
        Assert.Equal(["other"], aliases.Select(a => a.GetProperty("label").GetString()));
        var left = await DeploymentsAsync(world);
        Assert.Equal(["other", "pinned"], left.Select(d => d.GetProperty("git").GetProperty("branch").GetString()).Order(StringComparer.Ordinal));
        Assert.Contains("site_deployment.deleted", await SiteOutboxAsync(world.Owner, world.Project));
        Assert.Equal((HttpStatusCode.OK, "<p>kept preview</p>"), await world.Client.SiteTextAsync("other--blog"));
    }

    // covers: AC-19
    [Fact]
    public async Task No_token_jwt_or_codeload_secret_reaches_a_log_event_audit_row_job_or_answer()
    {
        await using var world = await StartAsync(settings: new Dictionary<string, string>
        {
            ["Logging:LogLevel:Default"] = "Debug",
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore"] = "Information",
            ["Logging:LogLevel:Npgsql"] = "Information",
        });
        var bodies = new StringBuilder();
        async Task SendAsync(HttpRequestMessage request)
        {
            using var response = await world.Client.SendAsync(request, Cancel);
            bodies.AppendLine(await response.Content.ReadAsStringAsync(Cancel));
        }

        await SendAsync(Sites(HttpMethod.Post, "/blog/github", world.Admin, world.Project, DefaultLink));
        await PushAsync(world, "main", "prod v2");
        var head = await PushAsync(world, "feature", "preview v1");
        await SendAsync(github.Stub.Delivery("pull_request", GitHubStub.PullRequestBody(world.Repository, "opened", 7, "feature", head)));
        await RunAsync(world);
        Assert.NotEmpty(github.Stub.Comments);
        await SendAsync(Sites(HttpMethod.Post, "/blog/github/deploy", world.Admin, world.Project, new { branch = "feature" }));
        github.Stub.Fault = GitHubStubFault.ArchiveGone;
        await PushAsync(world, "feature", "preview v2");
        github.Stub.Fault = GitHubStubFault.None;
        await SendAsync(github.Stub.Delivery("pull_request", GitHubStub.PullRequestBody(world.Repository, "closed", 7, "feature", head)));
        await RunAsync(world);
        await SendAsync(Sites(HttpMethod.Get, "/blog/github", world.Admin, world.Project));
        await SendAsync(Sites(HttpMethod.Get, "/blog/aliases", world.Admin, world.Project));
        await SendAsync(Sites(HttpMethod.Get, "/blog/deployments", world.Admin, world.Project));
        using (var scope = world.Host.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
            var job = ActivatorUtilities.CreateInstance<PrunePreviewsJob>(scope.ServiceProvider);
            await job.HandleAsync(new JobContext<NoPayload>(JobId.New(), new NoPayload(), 1, null, null, DateTimeOffset.UtcNow), Cancel);
        }

        await world.Host.FlushLogsAsync();

        var rows = new StringBuilder();
        foreach (var sql in new[]
        {
            "SELECT coalesce(string_agg(payload::text, E'\\n'), '') FROM core.outbox_events",
            "SELECT coalesce(string_agg(payload::text, E'\\n'), '') FROM core.events",
            "SELECT coalesce(string_agg(coalesce(diff::text, '') || ' ' || coalesce(target_id, ''), E'\\n'), '') FROM core.audit_events",
            "SELECT coalesce(string_agg(payload::text, E'\\n'), '') FROM core.jobs",
            "SELECT coalesce(string_agg(coalesce(convert_from(response_body, 'UTF8'), ''), E'\\n'), '') FROM core.idempotency_keys",
            "SELECT coalesce(string_agg(message || ' ' || coalesce(fields::text, ''), E'\\n'), '') FROM logs.entries",
            "SELECT coalesce(string_agg(text, E'\\n'), '') FROM sites.build_logs",
        })
        {
            rows.AppendLine(await ScalarAsync<string>(world.Owner, sql, Cancel));
        }

        Assert.NotEmpty(github.Stub.IssuedTokens);
        var needles = new List<(string Name, string Value)>
        {
            ("client secret", github.Stub.ClientSecret),
            ("webhook secret", github.Stub.WebhookSecret),
            ("private key", "PRIVATE KEY"),
            ("codeload token", "codeload_"),
            ("jwt", "eyJ"),
        };
        needles.AddRange(github.Stub.IssuedTokens.Select(t => ("installation token", t)));
        foreach (var (where, text) in new[] { ("logs", world.Host.Logs.AllText), ("answers", bodies.ToString()), ("rows", rows.ToString()) })
        {
            foreach (var (name, value) in needles)
            {
                Assert.False(text.Contains(value, StringComparison.Ordinal), $"The {name} reached the {where}.");
            }
        }

        // The comment carries only Orvano's own values: its marker, the site's name and addresses, never a token.
        var comment = Assert.Single(github.Stub.Comments.Values);
        Assert.StartsWith("<!-- orvano:preview:", comment.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(needles, n => comment.Body.Contains(n.Value, StringComparison.Ordinal));
    }

    // covers: AC-12, AC-20
    [Fact]
    public async Task An_installation_says_whether_it_accepted_the_pull_requests_permission()
    {
        await using var world = await StartAsync();

        var granted = await JsonAsync(await world.Client.SendAsync(Request(HttpMethod.Get, "/v1/github/installations", world.Admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.All(granted.GetProperty("data").EnumerateArray(), i => Assert.True(i.GetProperty("pull_request_comments").GetBoolean()));

        // An App made before this release: no pull requests permission and no pull_request event.
        github.Stub.PullRequestPermission = false;
        var older = await JsonAsync(await world.Client.SendAsync(Request(HttpMethod.Get, "/v1/github/installations", world.Admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.NotEmpty(older.GetProperty("data").EnumerateArray());
        Assert.All(older.GetProperty("data").EnumerateArray(), i => Assert.False(i.GetProperty("pull_request_comments").GetBoolean()));
    }

    // covers: AC-9 (review: a closed event that runs before its older opened)
    [Fact]
    public async Task A_closed_pull_request_stays_closed_when_its_older_opened_event_runs_late()
    {
        await using var world = await StartAsync(DefaultLink);
        var head = await PushAsync(world, "feature", "pr v1");
        var now = DateTimeOffset.UtcNow;

        // closed arrives and runs first; the opened event GitHub sent before it runs afterwards (a retry or a reorder).
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "closed", 9, "feature", head, now));
        await RunAsync(world);
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "opened", 9, "feature", head, now.AddMinutes(-1)));
        await RunAsync(world);

        var alias = (await AliasesAsync(world)).Single(a => a.GetProperty("kind").GetString() == "pull_request");
        Assert.True(alias.GetProperty("closed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, alias.GetProperty("deployment_id").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await world.Client.SiteTextAsync("pr-9--blog")).Status);
        Assert.Empty(github.Stub.Comments);

        // A later reopen still opens it.
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "reopened", 9, "feature", head, now.AddMinutes(1)));
        await RunAsync(world);
        Assert.Equal((HttpStatusCode.OK, "<p>pr v1</p>"), await world.Client.SiteTextAsync("pr-9--blog"));
    }

    // covers: AC-6 (superseded)
    [Fact]
    public async Task An_older_push_that_runs_after_a_newer_one_makes_no_deployment()
    {
        await using var world = await StartAsync(DefaultLink);
        var older = await DeliverPushAsync(world, "main", "older");
        await HoldJobsAsync(world, "sites.deploy_push", older);
        var newer = await DeliverPushAsync(world, "main", "newer");
        await RunAsync(world);
        Assert.Equal((HttpStatusCode.OK, "<p>newer</p>"), await world.Client.SiteTextAsync("blog"));

        await HoldJobsAsync(world, "sites.deploy_push", older, hold: false);
        await RunAsync(world);

        var deployment = Assert.Single(await DeploymentsAsync(world));
        Assert.Equal(newer, deployment.GetProperty("git").GetProperty("commit").GetString());
        Assert.Equal((HttpStatusCode.OK, "<p>newer</p>"), await world.Client.SiteTextAsync("blog"));
    }

    // covers: AC-6 (duplicate_commit), AC-14
    [Fact]
    public async Task Deploying_a_commit_that_is_already_live_makes_no_second_deployment()
    {
        await using var world = await StartAsync(DefaultLink);
        var commit = await PushAsync(world, "main", "once");

        var answer = await JsonAsync(await world.Client.SendAsync(Sites(HttpMethod.Post, "/blog/github/deploy", world.Admin, world.Project, new { branch = "main" }), Cancel),
            HttpStatusCode.OK, Cancel);
        Assert.Equal(commit, answer.GetProperty("commit").GetString());
        await RunAsync(world);

        Assert.Single(await DeploymentsAsync(world));
    }

    private static async Task LinkAsync(World world, object link) =>
        await JsonAsync(await world.Client.SendAsync(Sites(HttpMethod.Post, "/blog/github", world.Admin, world.Project, link), Cancel), HttpStatusCode.OK, Cancel);

    private static async Task DeployNowAsync(World world)
    {
        await JsonAsync(await world.Client.SendAsync(Sites(HttpMethod.Post, "/blog/github/deploy", world.Admin, world.Project, new { }), Cancel), HttpStatusCode.OK, Cancel);
        await RunAsync(world);
    }

    // covers: AC-6 (duplicate_commit after a link change), AC-14
    [Fact]
    public async Task A_branch_that_becomes_production_deploys_the_commit_its_preview_already_has()
    {
        await using var world = await StartAsync(DefaultLink);
        await PushAsync(world, "release", "release v1");
        Assert.Equal(HttpStatusCode.NotFound, (await world.Client.SiteTextAsync("blog")).Status);

        await LinkAsync(world, new { repository = Repo, production_branch = "release", folder = "site" });
        await DeployNowAsync(world);

        Assert.Equal((HttpStatusCode.OK, "<p>release v1</p>"), await world.Client.SiteTextAsync("blog"));
        Assert.Equal(2, (await DeploymentsAsync(world)).Length);

        // The link did not change since, so the same commit again is a duplicate.
        await DeployNowAsync(world);
        Assert.Equal(2, (await DeploymentsAsync(world)).Length);
    }

    // covers: AC-6 (duplicate_commit after a link change), AC-14
    [Fact]
    public async Task A_changed_folder_deploys_the_same_commit_again()
    {
        await using var world = await StartAsync(DefaultLink);
        await PushAsync(world, "main", "whole site");

        await LinkAsync(world, new { repository = Repo, production_branch = "main", folder = "site/about" });
        await DeployNowAsync(world);

        Assert.Equal((HttpStatusCode.OK, "<p>about</p>"), await world.Client.SiteTextAsync("blog"));
    }

    // covers: AC-6 (the folder read again before the insert)
    [Fact]
    public async Task A_folder_changed_during_the_download_is_the_one_that_deploys()
    {
        await using var world = await StartAsync(DefaultLink);
        github.Stub.OnArchive = async () =>
        {
            github.Stub.OnArchive = null;
            await LinkAsync(world, new { repository = Repo, production_branch = "main", folder = "site/about" });
        };
        await PushAsync(world, "main", "old folder");
        Assert.Empty(await DeploymentsAsync(world));

        await HoldJobsAsync(world, "sites.deploy_push", "main", hold: false);
        await RunAsync(world);

        Assert.Single(await DeploymentsAsync(world));
        Assert.Equal((HttpStatusCode.OK, "<p>about</p>"), await world.Client.SiteTextAsync("blog"));
    }

    // covers: AC-9 (a push that lands between the opened event and its job)
    [Fact]
    public async Task A_push_right_after_the_pull_request_opened_still_gets_its_preview()
    {
        await using var world = await StartAsync(new { repository = Repo, production_branch = "main", folder = "site", previews = "pull_requests" });
        var now = DateTimeOffset.UtcNow;
        var first = GitHubStub.NewCommit();
        world.Repository.Branches["topic"] = first;
        world.Repository.Archives[first] = Source(first, "first");
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "opened", 12, "topic", first, now.AddSeconds(-5)));

        // No alias yet, so the push itself deploys nothing; the opened event's own deploy finds the branch moved on.
        var second = await DeliverPushAsync(world, "topic", "second");
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "synchronize", 12, "topic", second, now));
        await RunAsync(world);
        await RunAsync(world);

        Assert.Equal((HttpStatusCode.OK, "<p>second</p>"), await world.Client.SiteTextAsync("pr-12--blog"));
        Assert.Equal(second, Assert.Single(await DeploymentsAsync(world)).GetProperty("git").GetProperty("commit").GetString());

        // A later commit is the push's to judge: one that leaves the folder alone deploys nothing, through the event neither.
        var third = GitHubStub.NewCommit();
        world.Repository.Branches["topic"] = third;
        world.Repository.Archives[third] = Source(third, "third");
        await DeliverAsync(world, "push", GitHubStub.PushBody(world.Repository, "topic", third, ["README.md"]));
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "synchronize", 12, "topic", third, now.AddSeconds(5)));
        await RunAsync(world);
        await RunAsync(world);
        Assert.Single(await DeploymentsAsync(world));
    }

    /// <summary>A site with previews for pull requests only, whose pull request 12 of <c>topic</c> was deployed once and closed.</summary>
    private async Task<(World World, string Head, DateTimeOffset At)> ClosedPullRequestAsync()
    {
        var world = await StartAsync(new { repository = Repo, production_branch = "main", folder = "site", previews = "pull_requests" });
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        var head = GitHubStub.NewCommit();
        world.Repository.Branches["topic"] = head;
        world.Repository.Archives[head] = Source(head, "first");
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "opened", 12, "topic", head, at));
        await RunAsync(world);
        await RunAsync(world);
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "closed", 12, "topic", head, at.AddSeconds(1)));
        await RunAsync(world);
        Assert.Single(await DeploymentsAsync(world));
        Assert.Equal(HttpStatusCode.NotFound, (await world.Client.SiteTextAsync("pr-12--blog")).Status);
        return (world, head, at.AddSeconds(2));
    }

    // covers: AC-9 (a push that lands between the reopened event and its job, with the branch's older deployment there)
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_push_right_after_the_pull_request_reopened_still_gets_its_preview(bool synchronizeFirst)
    {
        var (world, head, at) = await ClosedPullRequestAsync();
        await using var _w = world;
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "reopened", 12, "topic", head, at));
        var next = GitHubStub.NewCommit();
        world.Repository.Branches["topic"] = next;
        world.Repository.Archives[next] = Source(next, "second");
        var push = await DeliverAsync(world, "push", GitHubStub.PushBody(world.Repository, "topic", next, ["site/index.html"]));
        Assert.Equal(0, push.GetProperty("queued").GetInt32()); // the alias is still closed

        if (synchronizeFirst)
        {
            await HoldJobsAsync(world, "sites.pull_request", "reopened");
            await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "synchronize", 12, "topic", next, at.AddSeconds(1)));
            await world.Host.RunDueJobsAsync();
            await HoldJobsAsync(world, "sites.pull_request", "reopened", hold: false);
        }
        else
        {
            await world.Host.RunDueJobsAsync();
            await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "synchronize", 12, "topic", next, at.AddSeconds(1)));
        }

        await RunAsync(world);
        await RunAsync(world);

        Assert.Equal((HttpStatusCode.OK, "<p>second</p>"), await world.Client.SiteTextAsync("pr-12--blog"));
        Assert.Equal(2, (await DeploymentsAsync(world)).Length);
        Assert.Contains(next[..7], Assert.Single(github.Stub.Comments.Values).Body, StringComparison.Ordinal);
    }

    // covers: AC-9 (reopening deploys nothing that is there, and a push the folder filter skipped stays skipped)
    [Fact]
    public async Task A_reopened_pull_request_deploys_nothing_for_a_commit_it_has_or_a_push_outside_the_folder()
    {
        var (world, head, at) = await ClosedPullRequestAsync();
        await using var _w = world;
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "reopened", 12, "topic", head, at));
        await RunAsync(world);
        await RunAsync(world);
        Assert.Equal((HttpStatusCode.OK, "<p>first</p>"), await world.Client.SiteTextAsync("pr-12--blog"));
        Assert.Single(await DeploymentsAsync(world));

        var next = GitHubStub.NewCommit();
        world.Repository.Branches["topic"] = next;
        world.Repository.Archives[next] = Source(next, "first");
        await DeliverAsync(world, "push", GitHubStub.PushBody(world.Repository, "topic", next, ["README.md"]));
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "synchronize", 12, "topic", next, at.AddSeconds(1)));
        await RunAsync(world);
        await RunAsync(world);
        Assert.Single(await DeploymentsAsync(world));
    }

    // covers: AC-9 (a deployment of the commit for production, or from before the link last changed, is not its preview)
    [Theory]
    [InlineData("pull_requests")]
    [InlineData("all")]
    public async Task A_pull_request_from_the_old_production_branch_gets_its_own_preview(string previews)
    {
        await using var world = await StartAsync(new { repository = Repo, production_branch = "release", folder = "site", previews });
        var head = await PushAsync(world, "release", "release v1");
        Assert.Equal((HttpStatusCode.OK, "<p>release v1</p>"), await world.Client.SiteTextAsync("blog"));

        await LinkAsync(world, new { repository = Repo, production_branch = "main", folder = "site", previews });
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "opened", 12, "release", head));
        await RunAsync(world);
        await RunAsync(world);

        Assert.Equal((HttpStatusCode.OK, "<p>release v1</p>"), await world.Client.SiteTextAsync("pr-12--blog"));
        Assert.Equal(["preview", "production"],
            (await DeploymentsAsync(world)).Select(d => d.GetProperty("git").GetProperty("target").GetString()!).Order(StringComparer.Ordinal));
    }

    // covers: AC-9 (the folder changed while the pull request was closed)
    [Theory]
    [InlineData("pull_requests")]
    [InlineData("all")]
    public async Task A_pull_request_reopened_after_the_folder_changed_shows_the_new_folder(string previews)
    {
        await using var world = await StartAsync(new { repository = Repo, production_branch = "main", folder = "site", previews });
        var head = GitHubStub.NewCommit();
        world.Repository.Branches["topic"] = head;
        world.Repository.Archives[head] = Source(head, "whole site");
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "opened", 12, "topic", head, at));
        await RunAsync(world);
        await RunAsync(world);
        Assert.Equal((HttpStatusCode.OK, "<p>whole site</p>"), await world.Client.SiteTextAsync("pr-12--blog"));
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "closed", 12, "topic", head, at.AddSeconds(1)));
        await RunAsync(world);

        await LinkAsync(world, new { repository = Repo, production_branch = "main", folder = "site/about", previews });
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "reopened", 12, "topic", head, at.AddSeconds(2)));
        await RunAsync(world);
        await RunAsync(world);

        Assert.Equal((HttpStatusCode.OK, "<p>about</p>"), await world.Client.SiteTextAsync("pr-12--blog"));
        Assert.Equal(2, (await DeploymentsAsync(world)).Length);
    }

    // covers: AC-9 (reopening while GitHub cannot say what the head is)
    [Fact]
    public async Task A_reopened_pull_request_whose_head_cannot_be_read_records_no_failure_for_a_deployed_commit()
    {
        var (world, head, at) = await ClosedPullRequestAsync();
        await using var _w = world;
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "reopened", 12, "topic", head, at));
        await world.Host.RunDueJobsAsync();
        Assert.Equal(1, await ScalarAsync<long>(world.Owner, """
            WITH last AS (UPDATE core.jobs SET attempts = 19 WHERE kind = 'sites.deploy_push' AND state = 'queued' RETURNING 1) SELECT count(*) FROM last
            """, Cancel));
        github.Stub.Fault = GitHubStubFault.RateLimited;
        await world.Host.RunDueJobsAsync();
        Assert.Equal(0, await ScalarAsync<long>(world.Owner, "SELECT count(*) FROM core.jobs WHERE kind = 'sites.deploy_push' AND state = 'queued'", Cancel));

        Assert.Equal("ready", Assert.Single(await DeploymentsAsync(world)).GetProperty("status").GetString());
        Assert.Equal((HttpStatusCode.OK, "<p>first</p>"), await world.Client.SiteTextAsync("pr-12--blog"));
    }

    // covers: AC-9 (a push's failed deploy is not made again, by the event or by the reopening's own deploy)
    [Fact]
    public async Task A_failed_deploy_of_a_push_after_the_reopening_is_not_made_again()
    {
        var (world, head, at) = await ClosedPullRequestAsync();
        await using var _w = world;
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "reopened", 12, "topic", head, at));
        await world.Host.RunDueJobsAsync();
        await HoldJobsAsync(world, "sites.deploy_push", "topic");

        github.Stub.Fault = GitHubStubFault.ArchiveGone;
        var next = await DeliverPushAsync(world, "topic", "second");
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "synchronize", 12, "topic", next, at.AddSeconds(1)));
        await RunAsync(world);
        github.Stub.Fault = GitHubStubFault.None;
        Assert.Equal(["failed", "ready"], (await DeploymentsAsync(world)).Select(d => d.GetProperty("status").GetString()!).Order(StringComparer.Ordinal));

        await HoldJobsAsync(world, "sites.deploy_push", "topic", hold: false);
        await RunAsync(world);
        await RunAsync(world);
        Assert.Equal(2, (await DeploymentsAsync(world)).Length);
    }

    // covers: AC-9, AC-11 (only the linked repository's deployments count)
    [Fact]
    public async Task A_pull_request_of_a_newly_linked_repository_never_shows_the_old_ones_preview()
    {
        await using var world = await StartAsync(DefaultLink);
        await PushAsync(world, "feature", "old repository");
        var commit = GitHubStub.NewCommit();
        var other = github.Stub.AddRepository("acme/other", 9102, Installation, "main", commit, Source(commit, "other main"));
        await LinkAsync(world, new { repository = "acme/other", production_branch = "main", folder = "site" });
        var head = GitHubStub.NewCommit();
        other.Branches["feature"] = head;
        other.Archives[head] = Source(head, "new repository");

        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(other, "opened", 7, "feature", head));
        await world.Host.RunDueJobsAsync();
        await HoldJobsAsync(world, "sites.deploy_push", "feature");
        await world.Host.RunDueJobsAsync();

        // Before the new repository's own first deployment there is nothing to serve, and the comment says so.
        Assert.Equal(HttpStatusCode.NotFound, (await world.Client.SiteTextAsync("pr-7--blog")).Status);
        Assert.Contains("Waiting", Assert.Single(github.Stub.Comments.Values).Body, StringComparison.Ordinal);

        await HoldJobsAsync(world, "sites.deploy_push", "feature", hold: false);
        await RunAsync(world);

        Assert.Equal((HttpStatusCode.OK, "<p>new repository</p>"), await world.Client.SiteTextAsync("pr-7--blog"));
        Assert.Contains(head[..7], Assert.Single(github.Stub.Comments.Values).Body, StringComparison.Ordinal);
    }

    // covers: AC-11 (the comment of a pull request whose alias ended meanwhile)
    [Fact]
    public async Task A_comment_made_while_the_site_moved_to_another_repository_is_not_kept_for_its_pull_request()
    {
        await using var world = await StartAsync(DefaultLink);
        var head = await PushAsync(world, "feature", "pr v1");
        var commit = GitHubStub.NewCommit();
        var other = github.Stub.AddRepository("acme/other", 9102, Installation, "main", commit, Source(commit, "other main"));
        var otherHead = GitHubStub.NewCommit();
        other.Branches["feature"] = otherHead;
        other.Archives[otherHead] = Source(otherHead, "other pr");
        github.Stub.OnComment = async () =>
        {
            // The first repository's comment is being made while the link changes and the other one's pull request 7 opens.
            github.Stub.OnComment = null;
            await LinkAsync(world, new { repository = "acme/other", production_branch = "main", folder = "site" });
            await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(other, "opened", 7, "feature", otherHead));
            await world.Host.RunDueJobsAsync();
        };
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "opened", 7, "feature", head));
        await RunAsync(world);
        Assert.Null(github.Stub.OnComment);
        await RunAsync(world);

        Assert.Equal(["acme/other", "acme/web"], github.Stub.Comments.Values.Select(c => c.Repository).Order(StringComparer.Ordinal));
        var kept = github.Stub.Comments.Values.Single(c => c.Repository == "acme/other");
        Assert.Contains(otherHead[..7], kept.Body, StringComparison.Ordinal);
        Assert.Equal(kept.Id, await ScalarAsync<long>(world.Owner, "SELECT comment_id FROM sites.aliases WHERE kind = 'pull_request'", Cancel));
    }

    // covers: AC-11 (one comment, whatever changes the alias while its ID is being stored)
    [Fact]
    public async Task A_deploy_that_moves_the_alias_while_the_comment_is_being_stored_keeps_the_comment()
    {
        await using var world = await StartAsync(new { repository = Repo, production_branch = "main", folder = "site", previews = "pull_requests" });
        var head = GitHubStub.NewCommit();
        world.Repository.Branches["topic"] = head;
        world.Repository.Archives[head] = Source(head, "from pr");
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "opened", 12, "topic", head));
        await world.Host.RunDueJobsAsync();
        await HoldJobsAsync(world, "sites.deploy_push", "topic");
        await world.Host.RunDueJobsAsync();
        var comment = Assert.Single(github.Stub.Comments.Values);
        Assert.Contains("Waiting", comment.Body, StringComparison.Ordinal);

        // Back to the moment before the comment's ID is stored, then store it without committing: the deploy has read the
        // alias with no comment by the time it waits for this row.
        await ExecuteAsync(world.Owner, "UPDATE sites.aliases SET comment_id = NULL", Cancel);
        await using var storing = new Npgsql.NpgsqlConnection(world.Owner);
        await storing.OpenAsync(Cancel);
        await using var stored = await storing.BeginTransactionAsync(Cancel);
        await using (var store = new Npgsql.NpgsqlCommand($"UPDATE sites.aliases SET comment_id = {comment.Id}", storing, stored))
        {
            Assert.Equal(1, await store.ExecuteNonQueryAsync(Cancel));
        }

        await HoldJobsAsync(world, "sites.deploy_push", "topic", hold: false);
        var deploy = world.Host.RunDueJobsAsync();
        await PipelineTestHost.WaitUntilAsync(
            async () => await ScalarAsync<long>(postgres.SuperuserFor(world.Owner),
                "SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND datname = current_database() AND query LIKE '%UPDATE sites.aliases%'", Cancel) == 1,
            TimeSpan.FromSeconds(20), "the deploy to wait for the alias row");
        await stored.CommitAsync(Cancel);
        await deploy;
        await RunAsync(world);

        var only = Assert.Single(github.Stub.Comments.Values);
        Assert.Equal(comment.Id, only.Id);
        Assert.Contains("Ready", only.Body, StringComparison.Ordinal);
    }

    // covers: AC-6 (the preview share of the deployment cap, limit_reached)
    [Fact]
    public async Task Previews_stop_at_ninety_percent_of_the_cap_and_leave_production_its_room()
    {
        await using var world = await StartAsync(DefaultLink, new Dictionary<string, string> { ["Sites:Deployments:MaxPerSite"] = "3" });
        await PushAsync(world, "feature", "p1");
        await PushAsync(world, "feature", "p2");

        // 90 % of 3 is 2: the third preview is refused and recorded, which uses the last slot.
        await PushAsync(world, "feature", "p3");
        var refused = (await DeploymentsAsync(world)).First();
        Assert.Equal("failed", refused.GetProperty("status").GetString());
        Assert.Equal("limit_reached", refused.GetProperty("failure").GetProperty("reason").GetString());
        Assert.Equal((HttpStatusCode.OK, "<p>p2</p>"), await world.Client.SiteTextAsync("feature--blog"));

        // Production is refused at the whole cap, with no failed row past it.
        await PushAsync(world, "main", "prod");
        Assert.Equal(3, (await DeploymentsAsync(world)).Length);
        Assert.Equal(HttpStatusCode.NotFound, (await world.Client.SiteTextAsync("blog")).Status);
    }

    // covers: AC-10 (a recreated branch keeps its alias)
    [Fact]
    public async Task A_branch_pushed_again_after_its_deletion_keeps_its_alias()
    {
        await using var world = await StartAsync(DefaultLink);
        await PushAsync(world, "feature", "first life");

        await DeliverAsync(world, "push", GitHubStub.DeletionBody(world.Repository, "feature"));
        await HoldJobsAsync(world, "sites.branch_deleted", "feature");
        await PushAsync(world, "feature", "second life");
        await HoldJobsAsync(world, "sites.branch_deleted", "feature", hold: false);
        await RunAsync(world);

        Assert.Single(await AliasesAsync(world));
        Assert.Equal((HttpStatusCode.OK, "<p>second life</p>"), await world.Client.SiteTextAsync("feature--blog"));
    }

    // covers: AC-6, AC-8, AC-16 (the Next.js path)
    [Fact]
    public async Task A_nextjs_site_builds_a_push_then_goes_live_and_moves_its_alias_when_ready()
    {
        var executor = new FakeExecutor();
        await using var world = await StartAsync(settings: null, executor: executor);
        await world.Client.CreateNextSiteAsync(world.Admin, world.Project);
        await JsonAsync(await world.Client.SendAsync(Sites(HttpMethod.Post, "/shop/github", world.Admin, world.Project,
            new { repository = Repo, production_branch = "main", folder = "web" }), Cancel), HttpStatusCode.OK, Cancel);

        async Task<string> PushNextAsync(string branch, string marker)
        {
            var commit = GitHubStub.NewCommit();
            world.Repository.Branches[branch] = commit;
            world.Repository.Archives[commit] = GitHubStub.Archive(Repo, commit,
                ("web/package.json", """{"name":"shop","scripts":{"build":"next build"},"dependencies":{"next":"16.0.0","react":"19.0.0","react-dom":"19.0.0"}}"""),
                ("web/next.config.mjs", "export default { output: 'standalone' };"),
                ("web/app/page.js", $"export default function Page() {{ return <p>{marker}</p>; }}"));
            await DeliverAsync(world, "push", GitHubStub.PushBody(world.Repository, branch, commit, ["web/app/page.js"]));
            await world.Host.RunDueJobsAsync();
            return commit;
        }

        var production = await PushNextAsync("main", "v1");
        var queued = Assert.Single((await GetAsync(world, "/shop/deployments")).GetProperty("data").EnumerateArray());
        Assert.Equal("queued", queued.GetProperty("status").GetString());
        Assert.Equal("github", queued.GetProperty("source").GetString());
        Assert.False(queued.GetProperty("production").GetBoolean());

        await world.Host.RunBuildsAsync();
        await RunAsync(world);
        var ready = await world.Client.SiteDeploymentAsync(world.Admin, world.Project, queued.GetProperty("id").GetString()!);
        Assert.Equal("ready", ready.GetProperty("status").GetString());
        Assert.True(ready.GetProperty("production").GetBoolean());
        Assert.Equal(production, ready.GetProperty("git").GetProperty("commit").GetString());

        // A preview's alias is made only when its build is ready.
        await PushNextAsync("feature", "v2");
        Assert.Empty((await GetAsync(world, "/shop/aliases")).GetProperty("data").EnumerateArray());
        await world.Host.RunBuildsAsync();
        await RunAsync(world);
        var alias = Assert.Single((await GetAsync(world, "/shop/aliases")).GetProperty("data").EnumerateArray());
        Assert.Equal("feature", alias.GetProperty("label").GetString());
        Assert.NotEqual(JsonValueKind.Null, alias.GetProperty("deployment_id").ValueKind);
        Assert.Equal(2, executor.Builds.Count);
    }
}
