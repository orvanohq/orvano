using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Executor;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Backups.Engine;
using Orvano.Modules.Backups.Jobs;
using Orvano.Modules.Backups.Persistence;
using Orvano.Wire;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.GitHubTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// A commit that fails with no answer from Postgres may have gone through: the files a site, a build or a backup row then
/// names are still there (specs 0055, 0066, 0076, 0082, 0087 and 0092). <see cref="StorageUnclearCommitTests"/> covers the buckets.
/// </summary>
public sealed class UnclearCommitTests(PostgresFixture postgres, GitHubStubFixture github) : IClassFixture<PostgresFixture>, IClassFixture<GitHubStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_function_build_that_committed_unseen_keeps_its_source_and_runs()
    {
        await using var run = await StartAsync();
        await run.Client.CreateFunctionAsync(run.Admin, run.Project);
        run.Breaker.Arm("INSERT INTO functions.builds", commits: true);

        using var response = await run.Client.SendAsync(Fn(HttpMethod.Post, "/hello/builds", run.Admin, run.Project, content: SourceForm(NodeSource())), Cancel);

        Assert.Equal(1, run.Breaker.Broken);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Single(run.Host.SourceFiles());
        await run.Host.RunBuildsAsync();
        Assert.Equal(["succeeded"], await ColumnAsync(run.Owner, "SELECT status FROM functions.builds", Cancel));
    }

    [Fact]
    public async Task A_site_deployment_that_committed_unseen_keeps_its_files_and_serves_them()
    {
        await using var run = await StartAsync();
        await run.Client.CreateSiteAsync(run.Admin, run.Project);
        run.Breaker.Arm("INSERT INTO sites.deployments", commits: true);

        using var response = await run.Client.UploadAsync(run.Admin, run.Project, SpaArchive());

        Assert.Equal(1, run.Breaker.Broken);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(3, run.Host.SiteFilesOnDisk().Length);
        var deployment = await ScalarAsync<string>(run.Owner, "SELECT core.typeid('sdp', id) FROM sites.deployments", Cancel);
        Assert.Equal((HttpStatusCode.OK, "<html>v1</html>"), await run.Client.SiteTextAsync(PreviewLabel(deployment!)));
    }

    [Fact]
    public async Task A_nextjs_deployment_that_committed_unseen_keeps_its_source_and_builds()
    {
        await using var run = await StartAsync();
        await run.Client.CreateNextSiteAsync(run.Admin, run.Project);
        run.Breaker.Arm("INSERT INTO sites.deployments", commits: true);

        using var response = await run.Client.UploadAsync(run.Admin, run.Project, NextSource(), "shop");

        Assert.Equal(1, run.Breaker.Broken);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Single(run.Host.SiteFilesOnDisk());
        await run.Host.RunBuildsAsync();
        Assert.Equal(["ready"], await ColumnAsync(run.Owner, "SELECT status FROM sites.deployments", Cancel));
    }

    [Theory]
    [InlineData("static")]
    [InlineData("nextjs")]
    [InlineData("function")]
    public async Task A_push_whose_deploy_committed_unseen_keeps_its_files(string kind)
    {
        github.Stub.Reset();
        await using var run = await StartAsync(GitHubStub.Settings(github.Stub));
        await CreateAppAsync(run.Client, run.Admin, github.Stub);
        var first = GitHubStub.NewCommit();
        byte[] Source(string commit) => GitHubStub.Archive("acme/web", commit,
            ("app/package.json", """{"name":"app","dependencies":{"next":"16.0.0"}}"""), ("app/index.js", "export default () => 'hi';"), ("app/index.html", "<p>hi</p>"));
        var repository = github.Stub.AddRepository("acme/web", 9301, 93, "main", first, Source(first));
        if (kind == "function")
        {
            await run.Client.CreateFunctionAsync(run.Admin, run.Project);
            await JsonAsync(await run.Client.SendAsync(Fn(HttpMethod.Post, "/hello/github", run.Admin, run.Project,
                new { repository = "acme/web", branch = "main", folder = "app" }), Cancel), HttpStatusCode.OK, Cancel);
        }
        else
        {
            await (kind == "nextjs" ? run.Client.CreateNextSiteAsync(run.Admin, run.Project, "blog") : run.Client.CreateSiteAsync(run.Admin, run.Project));
            await JsonAsync(await run.Client.SendAsync(Sites(HttpMethod.Post, "/blog/github", run.Admin, run.Project,
                new { repository = "acme/web", production_branch = "main", folder = "app" }), Cancel), HttpStatusCode.OK, Cancel);
        }

        var commit = GitHubStub.NewCommit();
        repository.Branches["main"] = commit;
        repository.Archives[commit] = Source(commit);
        using (await run.Client.SendAsync(github.Stub.Delivery("push", GitHubStub.PushBody(repository, "main", commit, ["app/index.html"])), Cancel))
        {
        }

        run.Breaker.Arm(kind == "function" ? "INSERT INTO functions.builds" : "INSERT INTO sites.deployments", commits: true);
        await run.Host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(1, run.Breaker.Broken);
        Assert.Equal(1L, await ScalarAsync<long>(run.Owner, kind == "function" ? "SELECT count(*) FROM functions.builds" : "SELECT count(*) FROM sites.deployments", Cancel));
        Assert.Equal(kind == "static" ? 3 : 1, kind == "function" ? run.Host.SourceFiles().Count : run.Host.SiteFilesOnDisk().Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_backup_whose_last_commit_gets_no_answer_keeps_its_files_only_when_its_row_says_succeeded(bool commits)
    {
        await using var run = await StartAsync();
        var id = BackupId.New();
        run.Breaker.Arm("SET status = 'succeeded'", commits);

        BackupOutcome outcome;
        using (var scope = run.Host.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
            outcome = await scope.ServiceProvider.GetRequiredService<BackupRunner>()
                .RunAsync(new BackupRequest(id, BackupKinds.Manual, null, Queued: false, RequestedBy: null), Cancel);
        }

        Assert.Equal(1, run.Breaker.Broken);
        Assert.Equal(commits, outcome.Succeeded);
        Assert.Equal(commits ? "succeeded" : "failed", await ScalarAsync<string>(run.Owner, "SELECT status FROM backups.runs WHERE id = $1", Cancel, id.Value));
        Assert.Equal(commits, File.Exists(Path.Combine(run.Host.BackupsRoot, id.ToString(), BackupManifest.FileName)));
        Assert.Equal(["backup.started", commits ? "backup.succeeded" : "backup.failed"],
            await ColumnAsync(run.Owner, "SELECT type FROM core.outbox_events WHERE type LIKE 'backup.%' ORDER BY seq", Cancel));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_project_restore_whose_success_gets_no_answer_says_what_happened_to_the_rows(bool commits)
    {
        await using var run = await StartAsync();
        var (project, key) = await run.Client.RowsProjectAsync(run.Admin, CreateTable("notes"), AddColumn("notes", "body", "text"));
        await run.Client.InsertAsync(key, project, "notes", new { body = "backed up" });
        await ExecuteAsync(postgres.SuperuserConnectionString,
            $"GRANT SET ON PARAMETER session_replication_role TO \"{new Npgsql.NpgsqlConnectionStringBuilder(run.Owner).Username}\"", Cancel);
        var projectId = ProjectId.Parse(project, null);
        var backup = BackupId.New();
        using (var scope = run.Host.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
            Assert.True((await scope.ServiceProvider.GetRequiredService<BackupRunner>()
                .RunAsync(new BackupRequest(backup, BackupKinds.Project, projectId, Queued: false, RequestedBy: null), Cancel)).Succeeded);
        }

        var schema = Orvano.Infrastructure.Database.ProjectSchema.SchemaName(projectId, DatabaseId.DefaultOf(projectId));
        await ExecuteAsync(run.Owner, $"UPDATE \"{schema}\".notes SET body = 'later'", Cancel);
        var restore = RestoreId.New();
        await ExecuteAsync(run.Owner, "INSERT INTO backups.restores (id, project_id, backup_id, status, requested_by, created_at) VALUES ($1, $2, $3, 'queued', $4, now())", Cancel,
            restore.Value, projectId.Value, backup.Value, Guid.NewGuid());
        run.Breaker.Arm("UPDATE backups.restores SET status = 'succeeded'", commits);

        await using (var scope = run.Host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
            await ActivatorUtilities.CreateInstance<RestoreProjectJob>(scope.ServiceProvider)
                .HandleAsync(new JobContext<RestoreProject>(JobId.New(), new RestoreProject(restore), 1, null, null, DateTimeOffset.UtcNow), Cancel);
        }

        Assert.Equal(1, run.Breaker.Broken);
        Assert.Equal([commits ? "backed up" : "later"], await ColumnAsync(run.Owner, $"SELECT body FROM \"{schema}\".notes", Cancel));
        Assert.Equal(commits ? "succeeded" : "failed", await ScalarAsync<string>(run.Owner, "SELECT status FROM backups.restores", Cancel));
        Assert.Equal(["db_restore.started", commits ? "db_restore.succeeded" : "db_restore.failed"],
            await ColumnAsync(run.Owner, "SELECT type FROM core.outbox_events WHERE type LIKE 'db_restore.%' ORDER BY seq", Cancel));
    }

    private async Task<Run> StartAsync(IReadOnlyDictionary<string, string>? settings = null)
    {
        var owner = await postgres.CreateDatabaseAsync();
        var breaker = new CommitBreaker(owner);
        var executor = new FakeExecutor();
        var host = await PipelineTestHost.Create(breaker.ConnectionString, settings: Settings(settings), consumers: false,
            configure: services => services.Replace(ServiceDescriptor.Singleton<IExecutorClient>(executor))).StartAsync(Cancel);
        var admin = await host.ClaimAsAdminAsync(Cancel);
        var client = host.Client();
        return new Run(host, client, breaker, owner, admin, await client.CreateProjectIdAsync(admin, "Unclear", Cancel));
    }

    private sealed record Run(OrvanoAppFactory Host, HttpClient Client, CommitBreaker Breaker, string Owner, TestSession Admin, string Project) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.DisposeAsync();
            await Breaker.DisposeAsync();
        }
    }
}
