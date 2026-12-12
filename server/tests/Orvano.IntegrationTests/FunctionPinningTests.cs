using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Modules.Functions.Executor;
using Orvano.Wire.Functions;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Runtime version pinning (spec 0055, AC-12): a build keeps the runtime and the exact base image reference it was queued
/// with, through a runtime change and through an Orvano upgrade that names another runtime image, and a finished build's
/// record (its <c>base_image_id</c> included) never changes and is never built again. The upgrade is played as a second
/// host on the same database and source folder with another <c>Functions:Runtimes:Registry</c>.
/// </summary>
public sealed class FunctionPinningTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private const string Before = "registry.example.com/before";

    private const string After = "registry.example.com/after";

    // covers: AC-12
    [Fact]
    public async Task A_build_keeps_the_runtime_and_base_it_was_queued_with_through_a_runtime_change_and_an_upgrade()
    {
        var key = OrvanoAppFactory.NewMasterKey();
        var root = Path.Combine(Path.GetTempPath(), "orvano-pinning-" + Guid.NewGuid().ToString("N"));
        var owner = await postgres.CreateDatabaseAsync();
        try
        {
            // Before the upgrade: a node22 build is queued, then the function moves to dart3 and a second build is queued.
            var first = new FakeExecutor { Behavior = BaseOf };
            string project, built, waiting;
            TestSession admin;
            await using (var host = await StartAsync(owner, key, root, Before, first))
            {
                admin = await host.ClaimAsAdminAsync(Cancel);
                using var client = host.Client();
                project = await client.CreateProjectIdAsync(admin, "Pinned", Cancel);
                await client.CreateFunctionAsync(admin, project);
                built = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
                await JsonAsync(await client.SendAsync(Fn(HttpMethod.Patch, "/hello", admin, project, new { runtime = "dart3" }), Cancel), System.Net.HttpStatusCode.OK, Cancel);

                await host.RunBuildsAsync();

                var spec = Assert.Single(first.Builds).Spec;
                Assert.Equal(Image(Before, "node22"), spec.BaseImage);
                Assert.Equal(FunctionRuntimes.Find("node22")!.BuildCommand, spec.Command);
                var record = await client.BuildAsync(admin, project, built);
                Assert.Equal("succeeded", record.GetProperty("status").GetString());
                Assert.Equal("node22", record.GetProperty("runtime").GetString());
                Assert.Equal(Image(Before, "node22"), record.GetProperty("base_image").GetString());
                Assert.Equal("sha256:before", record.GetProperty("base_image_id").GetString());

                var queued = await client.UploadBuildAsync(admin, project, NodeSource());
                waiting = queued.GetProperty("id").GetString()!;
                Assert.Equal("dart3", queued.GetProperty("runtime").GetString());
                Assert.Equal(Image(Before, "dart3"), queued.GetProperty("base_image").GetString());
            }

            // After the upgrade: the finished build is untouched and never rebuilt, the queued one keeps its reference,
            // and only a build made now names the new image.
            var second = new FakeExecutor { Behavior = BaseOf };
            await using (var host = await StartAsync(owner, key, root, After, second))
            {
                using var client = host.Client();
                var record = await client.BuildAsync(admin, project, built);
                Assert.Equal(Image(Before, "node22"), record.GetProperty("base_image").GetString());
                Assert.Equal("sha256:before", record.GetProperty("base_image_id").GetString());

                await host.RunBuildsAsync();
                Assert.Equal([(waiting, Image(Before, "dart3"))], second.Builds.Select(b => (b.Spec.BuildId, b.Spec.BaseImage)));
                Assert.Equal("sha256:before", (await client.BuildAsync(admin, project, waiting)).GetProperty("base_image_id").GetString());

                var fresh = (await client.UploadBuildAsync(admin, project, NodeSource())).GetProperty("id").GetString()!;
                await host.RunBuildsAsync();
                Assert.Equal(Image(After, "dart3"), second.Builds.Last().Spec.BaseImage);
                var now = await client.BuildAsync(admin, project, fresh);
                Assert.Equal(Image(After, "dart3"), now.GetProperty("base_image").GetString());
                Assert.Equal("sha256:after", now.GetProperty("base_image_id").GetString());

                Assert.DoesNotContain(second.Builds, b => b.Spec.BuildId == built);
                Assert.Empty(second.DeletedImages);
                var again = await client.BuildAsync(admin, project, built);
                Assert.Equal("sha256:before", again.GetProperty("base_image_id").GetString());
                Assert.Equal(record.GetProperty("finished_at").GetString(), again.GetProperty("finished_at").GetString());
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // The executor answers with an ID that says which registry the base came from.
    private static async Task<Orvano.Wire.Sandbox.SandboxBuildLine> BaseOf(FakeBuild build)
    {
        await build.StartAsync();
        return FakeExecutor.Succeeded(baseImage: build.Spec.BaseImage.StartsWith(Before, StringComparison.Ordinal) ? "sha256:before" : "sha256:after");
    }

    private static string Image(string registry, string runtime) => FunctionRuntimes.Find(runtime)!.Reference(registry, FunctionRuntimes.ReleaseVersion);

    private static Task<OrvanoAppFactory> StartAsync(string owner, string key, string root, string registry, FakeExecutor executor) =>
        PipelineTestHost.Create(owner, consumers: false, settings: Settings(new Dictionary<string, string>
        {
            ["Secrets:MasterKey"] = key,
            ["Functions:SourcePath"] = root,
            ["Functions:Runtimes:Registry"] = registry,
        }), configure: services => services.Replace(ServiceDescriptor.Singleton<IExecutorClient>(executor))).StartAsync(Cancel);
}
