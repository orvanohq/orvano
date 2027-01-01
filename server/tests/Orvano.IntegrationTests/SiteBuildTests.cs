using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Next.js deployments of spec 0082 through the API: uploads, builds, promote, retention and image removal (AC-1 to AC-7).</summary>
public sealed class SiteBuildTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-7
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
                lines = await ColumnAsync(superuser, "SELECT text FROM sites.build_logs ORDER BY seq", Cancel);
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
                await ExecuteAsync(superuser, "ALTER TABLE sites.build_logs RENAME TO build_logs_away", Cancel);
                await build.LogAsync("two");
                await Task.Delay(700, Cancel);
                await ExecuteAsync(superuser, "ALTER TABLE sites.build_logs_away RENAME TO build_logs", Cancel);
                await build.LogAsync("three");
                live = await StoredAsync(3);
                return FakeExecutor.Succeeded();
            },
        };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        superuser = postgres.SuperuserFor(owner);
        var project = await client.CreateProjectIdAsync(admin, "Shop", Cancel);
        await client.CreateNextSiteAsync(admin, project);
        var deployment = (await client.DeployAsync(admin, project, NextSource(), "shop")).GetProperty("id").GetString()!;

        await host.RunBuildsAsync();

        Assert.Equal(["one", "two", "three"], live);
        Assert.Equal("ready", (await client.SiteDeploymentAsync(admin, project, deployment)).GetProperty("status").GetString());
        Assert.Single(executor.Builds);
    }

    [Fact]
    public async Task A_site_takes_its_framework_on_create_and_update_and_refuses_another_value()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Shop", Cancel);

        var site = await client.CreateSiteAsync(admin, project);
        Assert.Equal("static", site.GetProperty("framework").GetString());
        await ProblemAsync(await client.SendAsync(Sites(HttpMethod.Post, "", admin, project, new { name = "x", framework = "rails" }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");

        var updated = await JsonAsync(await client.SendAsync(Sites(HttpMethod.Patch, "/blog", admin, project, new { framework = "nextjs" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("nextjs", updated.GetProperty("framework").GetString());
        var payloads = await SitePayloadsAsync(owner, project, "site.updated");
        Assert.Equal("nextjs", Assert.Single(payloads).GetProperty("framework").GetString());

        // A static deployment made before stays static and ready.
        await client.SendAsync(Sites(HttpMethod.Patch, "/blog", admin, project, new { framework = "static" }), Cancel);
        var deployment = await client.DeployAsync(admin, project, SpaArchive());
        Assert.Equal("static", deployment.GetProperty("kind").GetString());
        Assert.Equal("ready", deployment.GetProperty("status").GetString());
        Assert.Equal(deployment.GetProperty("created_at").GetString(), deployment.GetProperty("finished_at").GetString());
        var log = await client.SiteLogsAsync(admin, project, deployment.GetProperty("id").GetString()!, site: "blog");
        Assert.True(log.GetProperty("done").GetBoolean());
        Assert.Equal(0, log.GetProperty("lines").GetArrayLength());
    }

    [Fact]
    public async Task A_next_upload_refuses_a_fallback_a_source_without_package_json_and_a_project_past_its_build_cap()
    {
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor(), new Dictionary<string, string>
        {
            ["Sites:Builds:MaxActivePerProject"] = "1",
        });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Shop", Cancel);
        await client.CreateNextSiteAsync(admin, project);

        await ProblemAsync(await client.UploadAsync(admin, project, NextSource(), "shop", "?fallback=index.html"), HttpStatusCode.BadRequest,
            "request.validation_failed");
        var missing = await ProblemAsync(await client.UploadAsync(admin, project, Zip(("app/index.js", "x")), "shop"), HttpStatusCode.UnprocessableEntity,
            "site_deployment.archive_invalid");
        Assert.Contains("package.json", missing.GetProperty("detail").GetString(), StringComparison.Ordinal);

        var first = await client.DeployAsync(admin, project, NextSource(), "shop");
        var full = await ProblemAsync(await client.UploadAsync(admin, project, NextSource(), "shop"), HttpStatusCode.Conflict, "site_deployment.build_limit_reached");
        Assert.Contains("Sites:Builds:MaxActivePerProject", full.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // A dry run checks the whole archive and writes nothing.
        using (var dry = Sites(HttpMethod.Post, "/shop/deployments", admin, project, content: ArchiveForm(NextSource())))
        {
            dry.Headers.Add("Orvano-Dry-Run", "true");
            Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(dry, Cancel)).StatusCode);
        }

        await host.RunBuildsAsync();
        Assert.Equal("ready", (await client.SiteDeploymentAsync(admin, project, first.GetProperty("id").GetString()!)).GetProperty("status").GetString());
        await client.DeployAsync(admin, project, NextSource(), "shop");
    }

    [Fact]
    public async Task Only_a_ready_deployment_goes_to_production_and_a_failed_build_keeps_its_reason_and_loses_its_image()
    {
        var executor = new FakeExecutor
        {
            Behavior = async build =>
            {
                await build.StartAsync();
                await build.LogAsync("npm ERR! missing script", "stderr");
                return FakeExecutor.Failed("exit_code", 1);
            },
        };
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Shop", Cancel);
        await client.CreateNextSiteAsync(admin, project);

        var id = (await client.DeployAsync(admin, project, NextSource(), "shop", "?promote=true")).GetProperty("id").GetString()!;
        var queued = await ProblemAsync(await client.SendAsync(Sites(HttpMethod.Post, $"/shop/deployments/{id}/promote", admin, project), Cancel),
            HttpStatusCode.Conflict, "site_deployment.not_ready");
        Assert.Contains("deploy again", queued.GetProperty("hint").GetString(), StringComparison.Ordinal);

        await host.RunBuildsAsync();
        var failed = await client.SiteDeploymentAsync(admin, project, id);
        Assert.Equal("failed", failed.GetProperty("status").GetString());
        Assert.Equal("exit_code", failed.GetProperty("failure").GetProperty("reason").GetString());
        Assert.Equal(1, failed.GetProperty("failure").GetProperty("exit_code").GetInt64());
        Assert.False(failed.GetProperty("production").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteGetAsync(PreviewLabel(id, "shop"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SiteGetAsync("shop")).StatusCode);
        await ProblemAsync(await client.SendAsync(Sites(HttpMethod.Post, $"/shop/deployments/{id}/promote", admin, project), Cancel),
            HttpStatusCode.Conflict, "site_deployment.not_ready");

        Assert.Equal(["site.created", "site_deployment.created", "site_deployment.build_started", "site_deployment.build_failed"],
            await SiteOutboxAsync(owner, project));
        var payload = Assert.Single(await SitePayloadsAsync(owner, project, "site_deployment.build_failed"));
        Assert.Equal("exit_code", payload.GetProperty("failure_reason").GetString());
        Assert.False(payload.TryGetProperty("image_id", out _));

        await RunImageRemovalsAsync(host, owner);
        Assert.Equal(id, Assert.Single(executor.DeletedImages));
        Assert.Empty(Directory.GetFiles(host.SitesRoot, "*.tar", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_ready_build_expires_the_images_past_keep_images_except_both_pointers_and_a_site_delete_removes_the_rest()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string>
        {
            ["Sites:Builds:KeepImages"] = "1",
        });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Shop", Cancel);
        await client.CreateNextSiteAsync(admin, project);

        var ids = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add((await client.DeployAsync(admin, project, NextSource($"v{i}"), "shop", "?promote=true")).GetProperty("id").GetString()!);
            await host.RunBuildsAsync();
        }

        var site = await JsonAsync(await client.SendAsync(Sites(HttpMethod.Get, "/shop", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(ids[2], site.GetProperty("production_deployment_id").GetString());
        Assert.Equal(ids[1], site.GetProperty("previous_production_deployment_id").GetString());
        Assert.Equal("expired", (await client.SiteDeploymentAsync(admin, project, ids[0])).GetProperty("status").GetString());
        Assert.Equal("ready", (await client.SiteDeploymentAsync(admin, project, ids[1])).GetProperty("status").GetString());
        var gone = await client.SiteGetAsync(PreviewLabel(ids[0], "shop"));
        Assert.Equal(HttpStatusCode.Gone, gone.StatusCode);
        Assert.Equal("no-store", gone.Headers.CacheControl!.ToString());
        Assert.Single(await SitePayloadsAsync(owner, project, "site_deployment.expired"));
        Assert.Equal(3, (await SitePayloadsAsync(owner, project, "site.promoted")).Count);

        await RunImageRemovalsAsync(host, owner);
        Assert.Equal([ids[0]], executor.DeletedImages);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Sites(HttpMethod.Delete, "/shop", admin, project), Cancel)).StatusCode);
        await RunImageRemovalsAsync(host, owner);
        Assert.Equal([ids[0], .. ids], [.. executor.DeletedImages]);
    }

    [Fact]
    public async Task An_expired_deployment_s_event_names_its_own_source_and_commit()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor, new Dictionary<string, string>
        {
            ["Sites:Builds:KeepImages"] = "1",
        });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Shop", Cancel);
        await client.CreateNextSiteAsync(admin, project);
        var first = (await client.DeployAsync(admin, project, NextSource("v0"), "shop")).GetProperty("id").GetString()!;
        await host.RunBuildsAsync();

        // The first deployment came from GitHub; the upload that expires it did not.
        var commit = new string('c', 40);
        await ExecuteAsync(postgres.SuperuserFor(owner), """
            UPDATE sites.deployments SET source = 'github', git_repository = 'octo/shop', git_repository_id = 7, git_branch = 'main',
                   git_commit = $1, git_pushed_at = now(), git_target = 'production'
            """, Cancel, commit);
        await client.DeployAsync(admin, project, NextSource("v1"), "shop", "?promote=true");
        await host.RunBuildsAsync();

        var expired = Assert.Single(await SitePayloadsAsync(owner, project, "site_deployment.expired"));
        Assert.Equal(first, expired.GetProperty("deployment_id").GetString());
        Assert.Equal("github", expired.GetProperty("source").GetString());
        Assert.Equal(commit, expired.GetProperty("git_commit").GetString());
        var diff = JsonDocument.Parse((await ScalarAsync<string>(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'site_deployment.expired'", Cancel))!);
        Assert.DoesNotContain("upload", diff.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_promote_on_ready_build_leaves_production_to_a_newer_deployment_already_there()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Shop", Cancel);
        await client.CreateNextSiteAsync(admin, project);

        var older = (await client.DeployAsync(admin, project, NextSource("old"), "shop", "?promote=true")).GetProperty("id").GetString()!;
        await ExecuteAsync(postgres.SuperuserFor(owner), "UPDATE core.jobs SET run_at = now() + interval '1 day' WHERE kind = 'sites.run_build'", Cancel);
        var newer = (await client.DeployAsync(admin, project, NextSource("new"), "shop")).GetProperty("id").GetString()!;
        await host.RunBuildsAsync();
        await client.PromoteAsync(admin, project, newer, "shop");

        await ExecuteAsync(postgres.SuperuserFor(owner), "UPDATE core.jobs SET run_at = now() - interval '1 second' WHERE kind = 'sites.run_build'", Cancel);
        await host.RunBuildsAsync();
        Assert.Equal("ready", (await client.SiteDeploymentAsync(admin, project, older)).GetProperty("status").GetString());
        var site = await JsonAsync(await client.SendAsync(Sites(HttpMethod.Get, "/shop", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(newer, site.GetProperty("production_deployment_id").GetString());
    }

    [Fact]
    public async Task The_daily_sweep_fails_a_stale_build_and_deletes_an_orphan_source()
    {
        var executor = new FakeExecutor();
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, executor);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Shop", Cancel);
        await client.CreateNextSiteAsync(admin, project);
        var superuser = postgres.SuperuserFor(owner);

        var stale = (await client.DeployAsync(admin, project, NextSource(), "shop")).GetProperty("id").GetString()!;
        await ExecuteAsync(superuser, "UPDATE core.jobs SET run_at = now() + interval '1 day' WHERE kind = 'sites.run_build'", Cancel);
        await ExecuteAsync(superuser, "UPDATE sites.deployments SET created_at = now() - interval '1 day' WHERE kind = 'nextjs'", Cancel);
        var source = Assert.Single(Directory.GetFiles(host.SitesRoot, "*.tar", SearchOption.AllDirectories));
        var orphan = Path.Combine(Path.GetDirectoryName(source)!, $"{Guid.NewGuid():N}.tar");
        await File.WriteAllBytesAsync(orphan, [1, 2, 3], Cancel);
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddDays(-2));

        await ExecuteAsync(superuser,
            "INSERT INTO core.jobs (id, kind, payload, state, run_at, attempts, created_at) VALUES (gen_random_uuid(), 'sites.sweep', '{}', 'queued', now() - interval '1 second', 0, now())",
            Cancel);
        await host.RunBuildsAsync();

        var failed = await client.SiteDeploymentAsync(admin, project, stale);
        Assert.Equal("failed", failed.GetProperty("status").GetString());
        Assert.Equal("interrupted", failed.GetProperty("failure").GetProperty("reason").GetString());
        Assert.Equal("build interrupted", (await client.SiteLogsAsync(admin, project, stale)).GetProperty("lines")[0].GetProperty("text").GetString());
        Assert.Empty(Directory.GetFiles(host.SitesRoot, "*.tar", SearchOption.AllDirectories));
        Assert.Single(await SitePayloadsAsync(owner, project, "site_deployment.build_failed"));
    }

    private async Task RunImageRemovalsAsync(OrvanoAppFactory host, string owner)
    {
        await ExecuteAsync(postgres.SuperuserFor(owner), "UPDATE core.jobs SET run_at = now() - interval '1 second' WHERE kind = 'sites.delete_images' AND state = 'queued'",
            Cancel);
        await host.RunBuildsAsync();
    }
}
