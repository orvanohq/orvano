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

    private async Task<World> StartAsync(object? link = null, IReadOnlyDictionary<string, string>? settings = null)
    {
        var stub = github.Stub;
        stub.Reset();
        var (host, owner, admin) = await StartWithGitHubAsync(postgres, stub, more: settings);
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
        var head = await PushAsync(world, "other", "kept preview");
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "opened", 4, "other", head));
        await DeliverAsync(world, "pull_request", GitHubStub.PullRequestBody(world.Repository, "closed", 4, "other", head, DateTimeOffset.UtcNow.AddSeconds(1)));
        await RunAsync(world);

        var site = await ScalarAsync<Guid>(world.Owner, "SELECT id FROM sites.sites WHERE project_id = $1", Cancel, ProjectId.Parse(world.Project, null).Value);
        await ExecuteAsync(world.Owner, "UPDATE sites.aliases SET closed_at = now() - interval '30 days', deployment_id = NULL, updated_at = now() - interval '30 days' WHERE site_id = $1 AND kind = 'pull_request'",
            Cancel, site);
        await ExecuteAsync(world.Owner, "UPDATE sites.aliases SET updated_at = now() - interval '60 days' WHERE site_id = $1 AND label = 'feature'", Cancel, site);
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
        Assert.Equal(["other"], left.Select(d => d.GetProperty("git").GetProperty("branch").GetString()));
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
}
